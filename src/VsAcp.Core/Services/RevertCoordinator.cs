using VsAcp.Core.Abstractions;
using VsAcp.Core.Models;

namespace VsAcp.Core.Services;

/// <summary>What a revert would change on disk, split into the agent's files and everything else.</summary>
public sealed class RevertPreview
{
    /// <summary>
    /// The files the agent reported changing in the reverted turns, as restoring just those would change them.
    /// When <see cref="AgentFilesKnown"/> is false (history saved before this was recorded): every change.
    /// </summary>
    public required RestorePreview Agent { get; init; }

    /// <summary>
    /// Everything else a full restore would change: the user's own edits, other chats, shell changes the agent
    /// did not report, build output. Left alone unless the user asks for it. Empty when the agent's files are unknown.
    /// </summary>
    public required RestorePreview Other { get; init; }

    public bool AgentFilesKnown { get; init; }

    public bool HasChanges => Agent.HasChanges || Other.HasChanges;
}

/// <summary>
/// Orchestrates the data/agent side of "Revert to here": fork the agent session at the last kept reply (or, when
/// nothing is kept, drop it), then restore the workspace to a checkpoint and truncate persisted history by
/// creation-order ordinal. A revert the agent cannot follow (no clean cut, see <see cref="CutPoints"/>, or a failed
/// fork) throws before anything changes. The caller owns UI concerns (busy state, clearing/reloading
/// the session, notifying the host to reload editors).
/// <para>
/// The restore covers the files the agent reported changing in the discarded turns (the tool steps'
/// <see cref="PersistedMessage.ChangedFiles"/>); everything else is restored only when the user asks for it.
/// </para>
/// </summary>
public sealed class RevertCoordinator
{
    private readonly ICheckpointService _checkpointService;
    private readonly IChatService? _chatService;

    private static readonly RestorePreview NoChanges = new() { Modified = [], Recreated = [], Deleted = [] };

    public RevertCoordinator(ICheckpointService checkpointService, IChatService? chatService)
    {
        _checkpointService = checkpointService;
        _chatService = chatService;
    }

    /// <summary>
    /// The files the last <see cref="RevertAsync"/> could not restore (workspace-relative; still as they were). The
    /// rest of the revert was done, so the caller should tell the user.
    /// </summary>
    public IReadOnlyList<string> FailedFiles { get; private set; } = [];

    /// <summary>
    /// The files the agent reported changing in the turns a revert to <paramref name="checkpointId"/> discards
    /// (the target message's own turn and everything after it). Null when that is unknown: the target is not in
    /// <paramref name="messages"/>, or one of the discarded user messages was saved before tool steps recorded
    /// their files, in which case the revert restores everything as it always did.
    /// </summary>
    public static IReadOnlyCollection<string>? AgentChangedFiles(IReadOnlyList<PersistedMessage> messages, string checkpointId)
    {
        var target = messages.FirstOrDefault(m => m.CheckpointId == checkpointId);
        if (target is null) return null;

        var discarded = messages.Where(m => m.Ordinal >= target.Ordinal).ToList();
        if (discarded.Any(m => m.ItemType == nameof(ChatItemType.User) && !m.TracksChangedFiles)) return null;

        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in discarded)
            if (message.ChangedFiles is not null) files.UnionWith(message.ChangedFiles);
        return files;
    }

    /// <summary>What <see cref="RevertAsync"/> would change on disk, by group, without changing anything.</summary>
    public async Task<RevertPreview> PreviewAsync(string checkpointId, ISessionStore? store, string? sid)
    {
        var agentFiles = store is not null && sid is not null
            ? AgentChangedFiles(await store.GetMessagesAsync(sid), checkpointId)
            : null;
        var preview = await _checkpointService.PreviewRestoreAsync(checkpointId, agentFiles);
        return new RevertPreview { Agent = preview, Other = preview.Excluded ?? NoChanges, AgentFilesKnown = agentFiles is not null };
    }

    /// <summary>
    /// Reverts the workspace and history to the given checkpoint. The workspace restore covers the agent's
    /// files only, unless <paramref name="includeOther"/> (or the agent's files are unknown, see
    /// <see cref="AgentChangedFiles"/>), which restores every file. Returns the reverted user message
    /// (the one that owns the checkpoint) so the caller can restore its text and file attachments into
    /// the input for resubmission, or null when it cannot be determined.
    /// </summary>
    public async Task<PersistedMessage?> RevertAsync(string checkpointId, ISessionStore? store, string? sid, bool includeOther)
    {
        IReadOnlyList<PersistedMessage> allMessages = store is not null && sid is not null
            ? await store.GetMessagesAsync(sid)
            : [];

        // A Revert button belongs to a message of its own chat, so an unknown checkpoint is a misrouted request
        // (another tab's click). Going ahead would restore every file and truncate this chat to nothing.
        if (store is not null && sid is not null && allMessages.All(m => m.CheckpointId != checkpointId))
        {
            Serilog.Log.Warning("[Revert] Checkpoint {CheckpointId} is no message of chat {SessionId}; nothing reverted", checkpointId, sid);
            throw new InvalidOperationException($"Checkpoint {checkpointId} is not a message of this chat; nothing was reverted.");
        }

        var target = allMessages.FirstOrDefault(m => m.CheckpointId == checkpointId);

        // 1. The agent's side first, so a revert the agent cannot follow changes nothing. A fork copies the agent
        // session up to the last kept reply: the agent keeps the real conversation (tool calls and results included),
        // and the copy is a session of its own that a later VS load restores. Where no clean cut exists the chat
        // offers no Revert; a request for one anyway is refused here.
        var cut = target is null ? CutPoint.Fresh : CutPoints.At(CutPoints.Shape(allMessages), target.Id);
        Serilog.Log.Information("[Revert] Cut before the reverted message: {Kind} {AgentMessageId}", cut.Kind, cut.AgentMessageId);
        if (cut.Kind == CutKind.None)
            throw new ForkFailedException("The agent's conversation cannot be cut at this message: the turn before it did not end on a reply.");
        string? forkedSessionId = null;
        if (cut.Kind == CutKind.Fork && _chatService is not null)
        {
            forkedSessionId = await _chatService.ForkSessionAsync(cut.AgentMessageId!);
            Serilog.Log.Information("[Revert] Forked the agent session at {ForkPoint}", cut.AgentMessageId);
        }

        // 2. Restore workspace files: the agent's, or everything.
        var onlyPaths = includeOther ? null : AgentChangedFiles(allMessages, checkpointId);
        Serilog.Log.Information("[Revert] Restoring {Scope}", onlyPaths is null
            ? (includeOther ? "every file (the user asked)" : "every file (the agent's files are unknown)")
            : $"the agent's {onlyPaths.Count} file(s)");
        var restored = await _checkpointService.RestoreAsync(checkpointId, onlyPaths);
        FailedFiles = restored.Failed;
        if (restored.Failed.Count > 0)
            Serilog.Log.Warning("[Revert] {Count} file(s) could not be restored: {Files}", restored.Failed.Count, string.Join(", ", restored.Failed));

        // 3. Truncate the persisted messages before the reverted one. Its own checkpoint is kept (the restore point,
        // which a resend after the revert builds on); the later ones belong to the discarded history.
        List<string> discardedCheckpointIds = [];
        if (store is not null && sid is not null && target is not null)
        {
            discardedCheckpointIds = allMessages
                .Where(m => m.Ordinal > target.Ordinal && m.CheckpointId is not null)
                .Select(m => m.CheckpointId!)
                .ToList();
            Serilog.Log.Information("[Revert] checkpointId={CheckpointId} totalMessages={Total} keepUpToOrdinal={KeepUpTo}",
                checkpointId, allMessages.Count, target.Ordinal - 1);
            await store.TruncateMessagesAsync(sid, target.Ordinal - 1);
        }

        // 4. Drop this session's later checkpoints. Only those: the shadow repo is shared by every chat
        // tab of the workspace, so "everything newer than the target" would delete other tabs' restore points.
        await _checkpointService.DeleteCheckpointsAsync(discardedCheckpointIds);

        // 5. The chat's agent session is the fork, or (nothing kept) none: the next message starts a new one on the
        // running agent, and the persisted id is cleared so a later VS load does not session/load the old history.
        if (forkedSessionId is not null)
        {
            await SetPersistedAcpSessionIdAsync(store, sid, forkedSessionId);
        }
        else if (cut.Kind == CutKind.Fresh)
        {
            _chatService?.ResetSession();
            await SetPersistedAcpSessionIdAsync(store, sid, null);
        }

        return target;
    }

    private static async Task SetPersistedAcpSessionIdAsync(ISessionStore? store, string? sid, string? acpSessionId)
    {
        if (store is null || sid is null) return;

        var index = await store.GetSessionIndexAsync();
        var entry = index.FirstOrDefault(e => e.Id == sid);
        if (entry is null || entry.AcpSessionId == acpSessionId) return;

        entry.AcpSessionId = acpSessionId;
        await store.UpdateSessionAsync(entry);
        Serilog.Log.Information("[Revert] Persisted AcpSessionId {AcpSessionId} for session {SessionId}", acpSessionId ?? "(none)", sid);
    }
}

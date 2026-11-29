using AcpProtocol;
using VsAcp.Core.Models;

namespace VsAcp.Core.Abstractions;

public interface IChatService
{
    IAsyncEnumerable<string> SendMessageAsync(
        string userMessage,
        IReadOnlyList<ImageAttachment>? images = null,
        IReadOnlyList<string>? filePaths = null,
        IReadOnlyList<string>? folderPaths = null,
        IReadOnlyList<CodeSelection>? selections = null,
        CancellationToken cancellationToken = default);
    Task<string> GenerateTitleAsync(string userMessage, CancellationToken cancellationToken = default);

    /// <summary>
    /// The agent gave the session a title (<c>session_info_update</c>), typically once it has seen the first
    /// exchange. Raised on a background thread, possibly more than once; never with a blank title.
    /// </summary>
    event Action<string>? TitleChanged;

    /// <summary>Drops the agent session and stops the agent process; the next message starts a new one.</summary>
    void ClearHistory();

    /// <summary>
    /// Drops the agent session (closing it when the agent supports <c>session/close</c>) but keeps a healthy
    /// agent process, so the next message opens a new session on it instead of a cold start. Used by revert.
    /// </summary>
    void ResetSession();

    /// <summary>
    /// The agent can copy its session up to one of its messages: it advertises the unstable <c>session/fork</c> and is
    /// claude-agent-acp, the agent known to read the fork point (<see cref="Services.AgentPresets.ClaudeCodeAgentName"/>).
    /// ACP's <c>session/fork</c> itself copies the whole session, so an agent that ignores the fork point would keep the
    /// turns a revert discards. False until the agent has answered <c>initialize</c>.
    /// </summary>
    bool CanForkAtMessage { get; }

    /// <summary><see cref="CanForkAtMessage"/> may have changed (the agent (re)started). Raised on a background thread.</summary>
    event Action? CanForkAtMessageChanged;

    /// <summary>
    /// Replaces the agent session with a copy of it that ends at the agent's message <paramref name="agentMessageId"/>
    /// (the unstable <c>session/fork</c> with a fork point) and closes the old one. Used by revert, so the agent keeps
    /// the real conversation up to there. Starts the agent and loads its session first when the process is not running
    /// (e.g. Stop killed it). Returns the new session id; throws <see cref="ForkFailedException"/> when the agent cannot
    /// fork there, and the current session is then unchanged.
    /// </summary>
    Task<string> ForkSessionAsync(string agentMessageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Copies the agent session up to the agent's message <paramref name="agentMessageId"/> into a new session for
    /// another chat (<c>session/fork</c>), leaving this chat's session as it is, and lets go of the copy here
    /// (<c>session/close</c> when supported) so the other chat's agent process loads it. Starts the agent first like
    /// <see cref="ForkSessionAsync"/>. Returns the copy's id; throws <see cref="ForkFailedException"/> on failure.
    /// </summary>
    Task<string> ForkSessionForOtherChatAsync(string agentMessageId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The agent session was forked from another chat's: tells the agent, with the next message, that the workspace
    /// files were not rolled back to where the conversation was forked.
    /// </summary>
    void PrimeForkNote();

    /// <summary>
    /// Sends a cancel notification to the agent for the active session turn.
    /// The process stays alive; the agent should stop its current operation.
    /// </summary>
    void Cancel();

    /// <summary>
    /// Returns the session cost reported by the agent's latest <c>usage_update</c>, or null when the
    /// agent has not reported cost. Currency is in <see cref="Usage"/>.<c>Cost.Currency</c>.
    /// </summary>
    decimal? GetSessionCost();

    // --- Context usage (tokens / cost) ---

    /// <summary>Latest <c>usage_update</c> from the agent, or null if none has been received.</summary>
    UsageUpdate? Usage { get; }
    event Action? UsageChanged;

    // --- Config options (model selection, etc.) ---

    IReadOnlyList<SessionConfigOption> ConfigOptions { get; }
    Task SetConfigOptionAsync(string configId, string value, CancellationToken cancellationToken = default);
    event Action? ConfigOptionsChanged;

    // --- Available commands (slash commands) ---

    IReadOnlyList<AvailableCommand> AvailableCommands { get; }
    event Action? CommandsChanged;

    // --- Mode selection ---

    IReadOnlyList<SessionMode> AvailableModes { get; }
    string? CurrentModeId { get; }
    Task SetModeAsync(string modeId, CancellationToken cancellationToken = default);
    event Action? ModesChanged;
}

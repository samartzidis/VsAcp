using VsAcp.Core.Abstractions;
using VsAcp.Core.Models;
using VsAcp.Core.Services;

namespace VsAcp.ViewModels;

/// <summary>
/// Lightweight DTO for passing message data to the page (serialised camelCase). Property names must match
/// <c>ChatMessage</c> in Web/src/bridge/protocol.ts.
/// </summary>
public class ChatMessageData
{
    /// <summary>
    /// The single ChatMessage -> WebView DTO mapping for the whole app. <paramref name="messages"/> is the chat's ordered
    /// list holding <paramref name="m"/> at <paramref name="index"/>: whether Revert and Fork are offered on a message
    /// depends on its neighbours (<see cref="CutPoints"/>).
    /// </summary>
    public static ChatMessageData From(ChatMessage m, IReadOnlyList<(string Id, ChatItemType Type, string? AgentMessageId)> messages, int index) => new()
    {
        Id = m.Id,
        Type = m.Type.ToString(),
        Content = m.Content,
        ToolName = m.ToolName,
        Title = m.Title,
        Status = m.Status.ToString(),
        ExpanderTitle = m.ExpanderTitle,
        BodyMode = m.BodyMode.ToString(),
        Body = m.Body,
        Language = m.Language,
        IsStreaming = m.IsStreaming,
        ImageDataUris = m.ImageDataUris is null ? null : new List<string>(m.ImageDataUris),
        FileNames = m.FileNames is null ? null : new List<string>(m.FileNames),
        FolderNames = m.FolderNames is null ? null : new List<string>(m.FolderNames),
        Selections = m.Selections?.Select(s => new SelectionChip { Label = s.Label, Tooltip = s.FilePath }).ToList(),
        CheckpointId = m.CheckpointId,
        Rewind = CutPoints.At(messages, index).Kind switch
        {
            CutKind.Fresh => "fresh",
            CutKind.Fork => "fork",
            _ => "none"
        }
    };

    /// <summary>Every message of the chat's ordered list <paramref name="messages"/>.</summary>
    public static List<ChatMessageData> FromAll(IReadOnlyList<ChatMessage> messages)
    {
        var shape = CutPoints.Shape(messages);
        return messages.OrderBy(m => m.Ordinal).Select((m, i) => From(m, shape, i)).ToList();
    }

    public string Id { get; init; } = "";
    public string Type { get; init; } = "";
    public string Content { get; init; } = "";
    public string? ToolName { get; init; }
    public string Title { get; init; } = "";
    public string Status { get; init; } = "Pending";
    public string ExpanderTitle { get; init; } = "";
    public string BodyMode { get; init; } = "Markdown";
    public string? Body { get; init; }
    public string? Language { get; init; }
    public bool IsStreaming { get; init; }
    public List<string>? ImageDataUris { get; init; }
    public List<string>? FileNames { get; init; }

    /// <summary>Folder attachment names shown as chips on a user message. Display-only.</summary>
    public List<string>? FolderNames { get; init; }

    /// <summary>Pasted editor selections shown as chips (label + file path tooltip) on a user message.</summary>
    public List<SelectionChip>? Selections { get; init; }

    /// <summary>
    /// Workspace snapshot ID taken before this user message was sent.
    /// Populated only on user messages; carried to JS so the "Revert to here" button can pass it back.
    /// </summary>
    public string? CheckpointId { get; init; }

    /// <summary>
    /// How the agent's conversation can be cut at this message: "fresh" (nothing kept: any agent), "fork" (the agent
    /// session is forked there: only an agent that forks at a message) or "none" (no clean cut). The page offers
    /// "Revert to here" and "Fork from here" only where the cut works with the chat's agent.
    /// </summary>
    public string Rewind { get; init; } = "none";
}

public class SelectionChip
{
    public string Label { get; init; } = "";
    public string Tooltip { get; init; } = "";
}

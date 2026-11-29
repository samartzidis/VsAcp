using System.Collections.Concurrent;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.ComponentModelHost;
using VsAcp.Core.Abstractions;
using VsAcp.Core.Services;

namespace VsAcp.InlineDiff;

/// <summary>One row of the pending-changes list.</summary>
internal sealed record PendingFile(string FilePath, DiffKind Kind, int Added, int Removed, DiffSource Source);

/// <summary>
/// The Visual Studio half of one chat's pending-changes list: the editor adornments of the files in it, and the list's
/// Keep / Undo / open actions. What is pending (and its saving across restarts) is Core's <see cref="PendingChanges"/>.
/// </summary>
internal sealed class InlineDiffManager : IDisposable
{
    static readonly ConcurrentDictionary<string, InlineDiffManager> _fileRegistry =
        new(StringComparer.OrdinalIgnoreCase);

    internal static InlineDiffManager? GetManagerForFile(string filePath) =>
        _fileRegistry.TryGetValue(filePath, out var mgr) ? mgr : null;

    readonly IDiffBroker _diffBroker;
    readonly PendingChanges _pending;
    readonly AsyncPackage _package;

    /// <summary>Raised when the set of pending files, or the line counts of one of them, changes.</summary>
    internal event Action? PendingChanged;

    internal int PendingCount => _pending.Count;

    /// <summary>The files with a pending change (modified, created or deleted), ordered by path.</summary>
    internal IReadOnlyList<PendingFile> PendingFiles() =>
        _pending.All()
            .Select(c => new PendingFile(c.FilePath, c.Kind, c.AddedLines, c.RemovedLines, c.Source))
            .ToList();

    public InlineDiffManager(IDiffBroker diffBroker, PendingChanges pending, AsyncPackage package)
    {
        _diffBroker = diffBroker;
        _pending = pending;
        _package = package;
        _diffBroker.DiffCompleted += OnDiffCompleted;
    }

    /// <summary>
    /// Saves the list as chat <paramref name="chatId"/>'s from now on and lists again what it had pending when it was
    /// last saved (compared with the disk now), with adornments in the editors that are open.
    /// </summary>
    internal void AttachStore(string chatId)
    {
        UiThread.Post("InlineDiff restore", async () =>
        {
            // The reading runs on the thread pool; the editors are decorated back on the UI thread.
            var listed = await _pending.AttachStoreAsync(chatId);
            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            if (listed.Count == 0) return;
            Log($"Listed again from the saved list: {listed.Count} file(s)");
            foreach (var path in listed)
            {
                if (_pending.Get(path) is not { } change) continue;
                Register(change);
                AttachAdornmentIfOpen(path);
            }
            RaisePendingCountChanged();
        });
    }

    /// <summary>
    /// Shows the next (<paramref name="forward"/>) or previous pending change from the caret at <paramref name="line"/>
    /// of <paramref name="filePath"/> (see <see cref="HunkNavigation"/>): opens its file with the inline diff, puts the
    /// caret on the change and centres it. Returns false when there is nothing to go to.
    /// </summary>
    internal bool GoToAdjacent(string? filePath, int line, bool forward)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (HunkNavigation.Adjacent(_pending.All(), filePath, line, forward) is not { } target) return false;

        VsShellUtilities.OpenDocument(_package, target.Change.FilePath, Guid.Empty, out _, out _, out IVsWindowFrame? frame);
        frame?.Show();
        if (GetWpfTextView(frame) is not { } view) return false;
        InlineDiffAdornment.Attach(view, target.Change, this);

        var snapshot = view.TextSnapshot;
        var lineNumber = Math.Max(0, Math.Min(target.Hunk.NewStart, snapshot.LineCount - 1));
        var start = snapshot.GetLineFromLineNumber(lineNumber).Start;
        view.Caret.MoveTo(start);
        view.ViewScroller.EnsureSpanVisible(new Microsoft.VisualStudio.Text.SnapshotSpan(start, 0), EnsureSpanVisibleOptions.AlwaysCenter);
        view.VisualElement.Focus();
        return true;
    }

    /// <summary>The chat was deleted: its pending list is no longer saved, and the saved one is deleted.</summary>
    internal void DeleteSavedList() => _pending.DeleteStore();

    /// <summary>Keeps one file's changes (the list's per-file Keep): drops it and the editor adornment.</summary>
    internal void KeepFile(string filePath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_pending.Get(filePath) is null) return;
        KeepSession(filePath);
        DetachAdornment(filePath);
    }

    /// <summary>
    /// Undoes one file's change (the list's per-file Undo): a created file is deleted (and its editor closed), a
    /// deleted file is recreated, a modified one gets its original back. A modified file that is open is undone as
    /// one editor edit (Ctrl+Z brings the change back; see <see cref="InlineDiffAdornment.ReplaceText"/> for saving),
    /// otherwise the file on disk gets its exact original bytes back and an open document is reloaded.
    /// </summary>
    internal void UndoFile(string filePath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_pending.Get(filePath) is not { } change) return;
        var view = TryGetOpenView(filePath);
        if (view is not null && change.Kind == DiffKind.Modified
            && InlineDiffAdornment.ReplaceText(view, change.OriginalContent, this))
        {
            Log($"Undo in the editor: {filePath}");
            InlineDiffAdornment.DetachIfPresent(view);
            if (_pending.Remove(change)) Unregister(filePath);
            RaisePendingCountChanged();
            return;
        }
        UndoSession(filePath);
        if (view is not null) InlineDiffAdornment.DetachIfPresent(view);
        if (change.Kind == DiffKind.Added)
            CloseDocument(filePath);
        else if (view is not null)
            InlineDiffAdornment.ReloadDocument(view);
    }

    /// <summary>Opens a pending file in the editor with its diff adornment (a click on a row of the list). A deleted file has nothing to open.</summary>
    internal void OpenFile(string filePath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_pending.Get(filePath) is not { } change || change.Kind == DiffKind.Deleted) return;
        NavigateToFile(filePath);
    }

    /// <summary>Closes the editor of a file without saving (after Undo deleted a file the agent created).</summary>
    internal void CloseDocument(string filePath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (VsShellUtilities.IsDocumentOpen(_package, filePath, Guid.Empty, out _, out _, out IVsWindowFrame? frame))
                frame?.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave);
        }
        catch (Exception ex)
        {
            Log($"CloseDocument failed for {filePath}: {ex.Message}");
        }
    }

    public PendingChange? GetSession(string filePath) => _pending.Get(filePath);

    /// <summary>The editor saved the file after an Undo: its content is the user's, not a change to list again.</summary>
    internal void RecordSaved(string filePath) => _pending.RecordSaved(filePath);

    public void KeepSession(string filePath)
    {
        if (_pending.Keep(filePath)) Unregister(filePath);
        RaisePendingCountChanged();
    }

    /// <summary>
    /// Takes the text of the file's open editor as its current content, so the hunks follow what the user sees and
    /// types (the user's own edits count as changes against the start of the turn). Returns the change to draw, or
    /// null when nothing is pending any more (it is dropped).
    /// </summary>
    internal PendingChange? UpdateFromEditor(string filePath, string text)
    {
        var before = _pending.Get(filePath);
        var change = _pending.UpdateText(filePath, text);
        if (change is null) Unregister(filePath);
        if (!ReferenceEquals(change, before)) RaisePendingCountChanged();
        return change;
    }

    /// <summary>
    /// Keeps one hunk: it becomes part of the original, so it is no longer a change and Undo leaves it alone. Returns
    /// the change to draw, or null when that was the last hunk (it is dropped).
    /// </summary>
    internal PendingChange? KeepHunk(PendingChange change, LineHunk hunk)
    {
        var updated = _pending.KeepHunk(change, hunk);
        if (updated is null) Unregister(change.FilePath);
        RaisePendingCountChanged();
        return updated;
    }

    public void UndoSession(string filePath)
    {
        if (_pending.Undo(filePath) is null) return;
        Unregister(filePath);
        RaisePendingCountChanged();
    }

    /// <summary>Keeps every pending change of one group of the list (null = both groups).</summary>
    internal void AcceptAll(DiffSource? source = null)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        foreach (var path in _pending.KeepAll(source))
        {
            Unregister(path);
            DetachAdornment(path);
        }
        RaisePendingCountChanged();
    }

    /// <summary>Undoes every pending change of one group of the list (null = both groups).</summary>
    internal void RejectAll(DiffSource? source = null)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        foreach (var change in _pending.UndoAll(source))
        {
            Unregister(change.FilePath);
            DetachAdornment(change.FilePath);
            if (change.Kind == DiffKind.Added) CloseDocument(change.FilePath);
        }
        RaisePendingCountChanged();
    }

    void NavigateToFile(string filePath)
    {
        UiThread.Post("InlineDiff navigate", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try { OpenFileAndAttachAdornment(filePath); }
            catch (Exception ex) { Log($"NavigateToFile failed: {ex.Message}"); }
        });
    }

    void RaisePendingCountChanged()
    {
        PendingChanged?.Invoke();
    }

    void OnDiffCompleted(DiffRequest request)
    {
        Log($"DiffCompleted: {request.FilePath}");
        var update = _pending.Apply(request);
        if (update == PendingUpdate.None) return;

        var change = _pending.Get(request.FilePath);
        if (update == PendingUpdate.Removed || change is null)
        {
            // The agent put the file back as it was: remove the row and the adornment.
            Log("No change left - removing it from the list");
            Unregister(request.FilePath);
            RaisePendingCountChanged();
            UiThread.Post("InlineDiff detach", () =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                DetachAdornment(request.FilePath);
            });
            return;
        }

        Register(change);
        RaisePendingCountChanged();

        // Never opens the file: opening would take focus from wherever the user is typing and pile up a tab per
        // edited file. The pending list shows the change; the diff appears in an editor that is open or opened later
        // (InlineDiffTextViewListener).
        UiThread.Post("InlineDiff update", () =>
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            try
            {
                DetachAdornment(request.FilePath);
                AttachAdornmentIfOpen(request.FilePath);
            }
            catch (Exception ex)
            {
                Log($"Failed to decorate the open editor: {ex.Message}");
            }
        });
    }

    /// <summary>Decorates the editor of a pending file if it is open already; never opens it.</summary>
    void AttachAdornmentIfOpen(string filePath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var change = _pending.Get(filePath);
        if (change is null || change.Kind == DiffKind.Deleted) return;
        var view = TryGetOpenView(filePath);
        if (view is not null) InlineDiffAdornment.Attach(view, change, this);
    }

    /// <summary>
    /// Looks at every pending file on disk again and fixes the list (see <see cref="PendingChanges.ResyncWithDisk"/>).
    /// Call after something rewrote files behind the list's back (a revert to an earlier chat message).
    /// </summary>
    internal void ResyncWithDisk()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var changed = _pending.ResyncWithDisk();
        foreach (var (path, change) in changed)
        {
            if (change is null) Unregister(path);
            else Register(change);
            DetachAdornment(path);
            AttachAdornmentIfOpen(path);
        }
        if (changed.Count > 0) RaisePendingCountChanged();
    }

    void OpenFileAndAttachAdornment(string filePath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        VsShellUtilities.OpenDocument(_package, filePath, Guid.Empty,
            out _, out _, out IVsWindowFrame? frame);
        frame?.Show();

        var wpfTextView = GetWpfTextView(frame);
        if (wpfTextView is null)
        {
            Log("Could not get IWpfTextView from frame");
            return;
        }

        var change = _pending.Get(filePath);
        if (change is null)
        {
            Log("The change was removed before the adornment could attach");
            return;
        }

        Log($"Attaching inline diff adornment to {filePath} ({change.Hunks.Count} hunks)");
        InlineDiffAdornment.Attach(wpfTextView, change, this);
    }

    static IWpfTextView? GetWpfTextView(IVsWindowFrame? frame)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (frame is null) return null;

        var vsTextView = VsShellUtilities.GetTextView(frame);
        if (vsTextView is null) return null;

        var editorAdaptersFactory = Package.GetGlobalService(typeof(SComponentModel))
            as IComponentModel;
        if (editorAdaptersFactory is null) return null;

        var adaptersFactory = editorAdaptersFactory.GetService<IVsEditorAdaptersFactoryService>();
        return adaptersFactory?.GetWpfTextView(vsTextView);
    }

    /// <summary>The editor view of a file that is already open, without opening it.</summary>
    IWpfTextView? TryGetOpenView(string filePath)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return VsShellUtilities.IsDocumentOpen(_package, filePath, Guid.Empty, out _, out _, out IVsWindowFrame? frame)
            ? GetWpfTextView(frame)
            : null;
    }

    void DetachAdornment(string filePath)
    {
        try
        {
            ThreadHelper.ThrowIfNotOnUIThread();

            var wpfTextView = TryGetOpenView(filePath);
            if (wpfTextView is not null)
                InlineDiffAdornment.DetachIfPresent(wpfTextView);
        }
        catch (Exception ex)
        {
            Log($"DetachAdornment failed for {filePath}: {ex.Message}");
        }
    }

    // A deleted file has no editor to decorate, and must not decorate one the user recreates later.
    void Register(PendingChange change)
    {
        if (change.Kind == DiffKind.Deleted) Unregister(change.FilePath);
        else _fileRegistry[change.FilePath] = this;
    }

    void Unregister(string filePath)
    {
        if (_fileRegistry.TryGetValue(filePath, out var owner) && owner == this)
            _fileRegistry.TryRemove(filePath, out _);
    }

    public void Dispose()
    {
        _diffBroker.DiffCompleted -= OnDiffCompleted;
        foreach (var change in _pending.All())
            Unregister(change.FilePath);
    }

    static void Log(string message)
    {
        Serilog.Log.Information("[InlineDiffManager] {Message}", message);
    }
}

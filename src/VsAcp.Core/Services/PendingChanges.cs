using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VsAcp.Core.Abstractions;
using VsAcp.Core.Configuration;

namespace VsAcp.Core.Services;

/// <summary>
/// One file's pending change: where it started (<see cref="Original"/>: the start of the turn that first changed it,
/// minus any hunks the user kept) and what it is now (<see cref="NewContent"/>: the file on disk, or the editor's text
/// while it is open), with the hunks between the two.
/// </summary>
public sealed class PendingChange
{
    public string FilePath { get; }

    /// <summary>The original as text and as the exact bytes an Undo writes back.</summary>
    public FileText Original { get; }

    public string OriginalContent => Original.Text;
    public string NewContent { get; }
    public IReadOnlyList<LineHunk> Hunks { get; }

    /// <summary>Whether the file was changed, created or deleted (relative to the start of the turn).</summary>
    public DiffKind Kind { get; }

    /// <summary>Whether the agent reported the change or a workspace scan found it (decides which group of the list it is in).</summary>
    public DiffSource Source { get; }

    /// <summary>Lines added relative to the original (for the pending-files list).</summary>
    public int AddedLines => Hunks.Sum(h => h.NewCount);

    /// <summary>Lines removed relative to the original.</summary>
    public int RemovedLines => Hunks.Sum(h => h.OldCount);

    public PendingChange(string filePath, FileText original, string newContent, DiffKind kind = DiffKind.Modified,
        DiffSource source = DiffSource.Agent)
    {
        FilePath = filePath;
        Original = original;
        NewContent = newContent;
        Kind = kind;
        Source = source;
        Hunks = LineDiff.Compute(original.Text, newContent);
    }
}

/// <summary>What <see cref="PendingChanges.Apply"/> did with a report.</summary>
public enum PendingUpdate
{
    /// <summary>Nothing changed (the report repeats what is listed, or changes nothing that is not listed).</summary>
    None,

    /// <summary>The file is listed now, or listed differently.</summary>
    Listed,

    /// <summary>The file was listed and no longer is (the change was undone).</summary>
    Removed,
}

/// <summary>
/// The pending-changes list of one chat (the Keep / Undo list and the editor's inline diff), without Visual Studio:
/// merging reports into one change per file, keeping hunks, undoing on disk, comparing with the disk again, and saving
/// the list so it survives a restart.
/// <para>
/// <b>Saving:</b> once <see cref="AttachStoreAsync"/> named the chat, the list goes to
/// <c>{project}\.vs\vsacp\sessions\pending-{chatId}.json</c> after every change (coalesced, in the background): each
/// file's path, kind, source and its original's id in the shadow repo (<see cref="ICheckpointService.StoreContent"/>,
/// the exact bytes). Opening the chat again reads the originals back and compares them with the disk: what is back to
/// its original drops out, the rest is listed again with the disk's content.
/// </para>
/// </summary>
public sealed class PendingChanges : IDisposable
{
    static readonly TimeSpan SaveDelay = TimeSpan.FromMilliseconds(200);
    static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    readonly ConcurrentDictionary<string, PendingChange> _changes = new(StringComparer.OrdinalIgnoreCase);
    readonly ICheckpointService _checkpoints;
    readonly ClientWrites? _clientWrites;
    readonly ILogger<PendingChanges> _logger;
    readonly string? _sessionsFolder;

    readonly object _saveGate = new();
    string? _storePath;
    Timer? _saveTimer;
    bool _disposed;

    // Shadow-repo ids of originals already stored, by the FileText instance (unchanged originals keep their instance).
    readonly Dictionary<FileText, string> _storedOriginals = new();

    public PendingChanges(ICheckpointService checkpoints, IOptions<VsAcpOptions> options, ILogger<PendingChanges> logger,
        ClientWrites? clientWrites = null)
    {
        _checkpoints = checkpoints;
        _clientWrites = clientWrites;
        _logger = logger;
        var o = options.Value;
        _sessionsFolder = o.HasProjectDirectory && !VsAcpPaths.IsNetworkPath(o.WorkingDirectory)
            ? VsAcpPaths.SessionsPath(o.WorkingDirectory)
            : null;
    }

    /// <summary>Where the list of chat <paramref name="chatId"/> is saved, or null without a local project folder.</summary>
    public static string PendingChangesFile(string sessionsFolder, string chatId) => Path.Combine(sessionsFolder, $"pending-{chatId}.json");

    public int Count => _changes.Count;

    public PendingChange? Get(string filePath) => _changes.TryGetValue(filePath, out var change) ? change : null;

    /// <summary>The files with a pending change (modified, created or deleted), ordered by path.</summary>
    public IReadOnlyList<PendingChange> All() =>
        _changes.Values.OrderBy(c => c.FilePath, StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>Paths of the pending files from one source, or all of them when <paramref name="source"/> is null.</summary>
    public IReadOnlyList<string> PathsFrom(DiffSource? source) =>
        _changes.Values.Where(c => source is null || c.Source == source).Select(c => c.FilePath).ToList();

    /// <summary>
    /// Merges a report of a changed file into the list. The original stays the one from the first report (the start of
    /// the turn that first changed the file); the kind and source follow <see cref="DiffKindRules"/>.
    /// </summary>
    public PendingUpdate Apply(DiffRequest request)
    {
        var existing = Get(request.FilePath);
        var original = existing?.Original ?? OriginalOf(request);

        // A file that was created or deleted stays that way across later edits; a file created and then
        // deleted again in the same turn is no change at all (kind == null).
        var kind = DiffKindRules.Merge(existing?.Kind, request.Kind);
        var source = DiffKindRules.MergeSource(existing?.Source, request.Source);
        var change = kind is { } k ? new PendingChange(request.FilePath, original, request.ProposedContent, k, source) : null;

        // A modification without hunks changes nothing. A created or deleted file counts even when it is empty.
        if (change is null || (change.Kind == DiffKind.Modified && change.Hunks.Count == 0))
        {
            if (existing is null || !Remove(existing)) return PendingUpdate.None;
            return PendingUpdate.Removed;
        }

        // A scan reporting what is already listed changes nothing (unless it now knows the agent made the change).
        if (request.FoundByScan && existing is not null && existing.Kind == change.Kind && existing.Source == change.Source
            && string.Equals(existing.NewContent, change.NewContent, StringComparison.Ordinal))
            return PendingUpdate.None;

        _changes[request.FilePath] = change;
        ScheduleSave();
        return PendingUpdate.Listed;
    }

    static FileText OriginalOf(DiffRequest request)
    {
        if (request.OriginalBytes is { } bytes)
        {
            var decoded = FileText.Decode(bytes);
            if (string.Equals(decoded.Text, request.OriginalContent, StringComparison.Ordinal)) return decoded;
        }
        return FileText.FromText(request.OriginalContent);
    }

    /// <summary>
    /// Takes <paramref name="text"/> (the file's open editor) as its current content. Returns the change to draw, or
    /// null when nothing is pending any more (the change is dropped).
    /// </summary>
    public PendingChange? UpdateText(string filePath, string text)
    {
        if (Get(filePath) is not { } change) return null;
        if (string.Equals(change.NewContent, text, StringComparison.Ordinal)) return change;

        var updated = new PendingChange(filePath, change.Original, text, change.Kind, change.Source);
        if (updated.Kind == DiffKind.Modified && updated.Hunks.Count == 0)
        {
            _logger.LogInformation("[Pending] Editor text is back to the original: {Path}", filePath);
            Remove(change);
            return null;
        }
        if (!_changes.TryUpdate(filePath, updated, change)) return Get(filePath);
        ScheduleSave();
        return updated;
    }

    /// <summary>
    /// Keeps one hunk of <paramref name="change"/>: it becomes part of the original, so it is no longer a change and
    /// Undo leaves it alone. Returns the change to draw, or null when that was the last hunk (the change is dropped).
    /// Does nothing to a change that was replaced in the meantime (returns the current one).
    /// </summary>
    public PendingChange? KeepHunk(PendingChange change, LineHunk hunk)
    {
        var filePath = change.FilePath;
        var original = change.Original.WithText(LineDiff.KeepHunk(change.OriginalContent, change.NewContent, hunk));
        var updated = new PendingChange(filePath, original, change.NewContent, change.Kind, change.Source);
        if (updated.Kind == DiffKind.Modified && updated.Hunks.Count == 0)
        {
            _logger.LogInformation("[Pending] Keep (last hunk): {Path}", filePath);
            return Remove(change) ? null : Get(filePath);
        }
        if (!_changes.TryUpdate(filePath, updated, change)) return Get(filePath);
        _logger.LogInformation("[Pending] Keep hunk at line {Line}: {Path}", hunk.NewStart + 1, filePath);
        ScheduleSave();
        return updated;
    }

    /// <summary>
    /// The editor saved the file after an Undo: what it holds now is the user's doing, not a change for the turn-end
    /// scan to list (<see cref="ClientWrites"/>).
    /// </summary>
    public void RecordSaved(string filePath) => _clientWrites?.RecordCurrent(filePath);

    /// <summary>Keeps a file's changes: drops it from the list. Returns whether it was listed.</summary>
    public bool Keep(string filePath)
    {
        if (!_changes.TryRemove(filePath, out _)) return false;
        _logger.LogInformation("[Pending] Keep: {Path}", filePath);
        ScheduleSave();
        return true;
    }

    /// <summary>Drops <paramref name="change"/> unless it was replaced in the meantime. Returns whether it did.</summary>
    public bool Remove(PendingChange change)
    {
        var entry = new KeyValuePair<string, PendingChange>(change.FilePath, change);
        if (!((ICollection<KeyValuePair<string, PendingChange>>)_changes).Remove(entry)) return false;
        ScheduleSave();
        return true;
    }

    /// <summary>
    /// Undoes a file's change on disk (a created file is deleted, anything else gets its exact original bytes back) and
    /// drops it. Returns the change that was undone, or null when the file was not listed. A failed write is logged.
    /// </summary>
    public PendingChange? Undo(string filePath)
    {
        if (!_changes.TryRemove(filePath, out var change)) return null;
        _logger.LogInformation("[Pending] Undo: reverting {Path}", filePath);
        try
        {
            DiffKindRules.RestoreOriginal(change.Kind, filePath, change.Original);
            // The user's Undo, not a change to list again (the scan compares with the turn checkpoint, which may be
            // newer than this original).
            _clientWrites?.Wrote(filePath, change.Kind == DiffKind.Added ? null : change.Original.Bytes);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Pending] Undo failed for {Path}: {Msg}", filePath, ex.Message);
        }
        ScheduleSave();
        return change;
    }

    /// <summary>Keeps every pending change of one group (null = both). Returns the paths it dropped.</summary>
    public IReadOnlyList<string> KeepAll(DiffSource? source)
    {
        var paths = PathsFrom(source).Where(p => _changes.TryRemove(p, out _)).ToList();
        _logger.LogInformation("[Pending] Keep all ({Source}): {Count} file(s)", source?.ToString() ?? "all", paths.Count);
        ScheduleSave();
        return paths;
    }

    /// <summary>Undoes every pending change of one group (null = both). Returns the changes it undid.</summary>
    public IReadOnlyList<PendingChange> UndoAll(DiffSource? source)
    {
        var undone = PathsFrom(source).Select(Undo).OfType<PendingChange>().ToList();
        _logger.LogInformation("[Pending] Undo all ({Source}): {Count} file(s)", source?.ToString() ?? "all", undone.Count);
        return undone;
    }

    /// <summary>
    /// Looks at every pending file on disk again and fixes the list: a file that is back to how it started drops out,
    /// a created file that is gone drops out, a modified one that is gone becomes deleted, and so on. Call after
    /// something rewrote files behind the list's back (a revert to an earlier chat message). Returns each path whose
    /// entry changed, with its new change (null = dropped).
    /// </summary>
    public IReadOnlyList<(string Path, PendingChange? Change)> ResyncWithDisk()
    {
        var changed = new List<(string, PendingChange?)>();
        foreach (var change in _changes.Values.ToList())
        {
            if (Get(change.FilePath) != change) continue;
            if (!TryReadDisk(change.FilePath, out var current)) continue;

            var kind = DiffKindRules.Classify(change.Kind != DiffKind.Added, change.OriginalContent, current);
            if (kind is null)
            {
                _logger.LogInformation("[Pending] Resync: nothing pending for {Path} any more", change.FilePath);
                if (Remove(change)) changed.Add((change.FilePath, null));
                continue;
            }
            if (kind == change.Kind && string.Equals(current ?? "", change.NewContent, StringComparison.Ordinal)) continue;

            _logger.LogInformation("[Pending] Resync: {Path} is now {Kind}", change.FilePath, kind);
            var updated = new PendingChange(change.FilePath, change.Original, current ?? "", kind.Value, change.Source);
            if (_changes.TryUpdate(change.FilePath, updated, change)) changed.Add((change.FilePath, updated));
        }
        if (changed.Count > 0) ScheduleSave();
        return changed;
    }

    /// <summary>The file's text (null = it is gone). False when it exists but cannot be read now.</summary>
    bool TryReadDisk(string path, out string? text)
    {
        text = null;
        try
        {
            if (File.Exists(path)) text = File.ReadAllText(path);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogInformation("[Pending] Could not read {Path}: {Msg}", path, ex.Message);
            return false;
        }
    }

    // ---- saving ----

    /// <summary>
    /// Saves the list as chat <paramref name="chatId"/>'s from now on, and first lists again what that chat had pending
    /// when it was last saved (compared with the disk now). A file listed already (a report came first) stays as it
    /// is. Returns the paths it listed. Does nothing without a local project folder.
    /// </summary>
    public Task<IReadOnlyList<string>> AttachStoreAsync(string chatId) => Task.Run(() => AttachStore(chatId));

    IReadOnlyList<string> AttachStore(string chatId)
    {
        if (_sessionsFolder is null || string.IsNullOrEmpty(chatId)) return Array.Empty<string>();
        var path = PendingChangesFile(_sessionsFolder, chatId);
        var listed = new List<string>();

        foreach (var entry in ReadStore(path))
        {
            if (string.IsNullOrEmpty(entry.Path) || Get(entry.Path) is not null) continue;

            FileText original;
            if (entry.Kind == DiffKind.Added) original = FileText.Empty;
            else if (entry.Original is { } id && _checkpoints.ReadContent(id) is { } bytes) original = FileText.Decode(bytes);
            else
            {
                _logger.LogInformation("[Pending] The saved original of {Path} is gone; not listed again", entry.Path);
                continue;
            }

            if (!TryReadDisk(entry.Path, out var current)) continue;
            if (DiffKindRules.Classify(entry.Kind != DiffKind.Added, original.Text, current) is not { } kind) continue;
            var change = new PendingChange(entry.Path, original, current ?? "", kind, entry.Source);
            if (change.Kind == DiffKind.Modified && change.Hunks.Count == 0) continue;
            if (!_changes.TryAdd(entry.Path, change)) continue;
            if (entry.Original is { } storedId)
                lock (_saveGate) _storedOriginals[original] = storedId;
            listed.Add(entry.Path);
        }

        _logger.LogInformation("[Pending] Chat {ChatId}: {Count} saved pending file(s) listed again", chatId, listed.Count);
        lock (_saveGate) _storePath = path;
        ScheduleSave();
        return listed;
    }

    IReadOnlyList<StoredEntry> ReadStore(string path)
    {
        try
        {
            if (!File.Exists(path)) return Array.Empty<StoredEntry>();
            var stored = JsonSerializer.Deserialize<StoredList>(File.ReadAllText(path), JsonOptions);
            return stored?.Files ?? new List<StoredEntry>();
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Pending] Could not read {Path}: {Msg}; starting with an empty list", path, ex.Message);
            return Array.Empty<StoredEntry>();
        }
    }

    void ScheduleSave()
    {
        lock (_saveGate)
        {
            if (_storePath is null || _disposed) return;
            _saveTimer ??= new Timer(_ => Save());
            _saveTimer.Change(SaveDelay, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Writes the list now (also what the coalesced background save runs).</summary>
    public void Save()
    {
        lock (_saveGate)
        {
            if (_storePath is not { } path) return;
            try
            {
                var entries = new List<StoredEntry>();
                var used = new HashSet<FileText>();
                foreach (var change in All())
                {
                    string? originalId = null;
                    if (change.Kind != DiffKind.Added)
                    {
                        if (!_storedOriginals.TryGetValue(change.Original, out originalId))
                        {
                            originalId = _checkpoints.StoreContent(change.Original.Bytes);
                            if (originalId is null) continue; // cannot be read back, so not worth saving
                            _storedOriginals[change.Original] = originalId;
                        }
                        used.Add(change.Original);
                    }
                    entries.Add(new StoredEntry { Path = change.FilePath, Kind = change.Kind, Source = change.Source, Original = originalId });
                }
                foreach (var stale in _storedOriginals.Keys.Where(k => !used.Contains(k)).ToList())
                    _storedOriginals.Remove(stale);

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (entries.Count == 0)
                {
                    if (File.Exists(path)) File.Delete(path);
                    return;
                }
                var temp = path + ".tmp";
                File.WriteAllText(temp, JsonSerializer.Serialize(new StoredList { Files = entries }, JsonOptions));
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            catch (Exception ex)
            {
                _logger.LogWarning("[Pending] Could not save {Path}: {Msg}", path, ex.Message);
            }
        }
    }

    /// <summary>The chat was deleted: stops saving its list and deletes what was saved (the tab's last save included).</summary>
    public void DeleteStore()
    {
        string? path;
        lock (_saveGate)
        {
            path = _storePath;
            _storePath = null;
            _saveTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }
        if (path is null) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("[Pending] Could not delete {Path}: {Msg}", path, ex.Message);
        }
    }

    public void Dispose()
    {
        Timer? timer;
        lock (_saveGate)
        {
            if (_disposed) return;
            _disposed = true;
            timer = _saveTimer;
        }
        timer?.Dispose();
        Save(); // what a pending timer would have written
    }

    sealed class StoredList
    {
        public int Version { get; set; } = 1;
        public List<StoredEntry> Files { get; set; } = new();
    }

    sealed class StoredEntry
    {
        public string Path { get; set; } = "";
        public DiffKind Kind { get; set; }
        public DiffSource Source { get; set; }
        public string? Original { get; set; }
    }
}

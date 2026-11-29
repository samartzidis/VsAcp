using Microsoft.Extensions.Logging;

namespace VsAcp.Core.Services;

/// <summary>
/// What a snapshot knew about each file when it read it: the blob it stored, the file's size and modified time at
/// that moment, and when the read happened. The next snapshot trusts a file as unchanged only when all of this still
/// holds (<see cref="Stat.Trusted"/>), the way git's index does; anything else is read again.
/// <para>
/// One text file beside the shadow repo, shared by the chat tabs of the workspace and rewritten whole after each
/// snapshot. It is only a cache: a missing, unreadable or older file makes the next snapshot read more, never less,
/// because every entry names the blob it is true for.
/// </para>
/// </summary>
internal sealed class FileStats
{
    /// <summary>
    /// A file modified this close to (or after) the moment it was read may have changed again within the same
    /// timestamp tick (FAT and network drives count in seconds), so its record is not trusted.
    /// </summary>
    static readonly long RacyWindowTicks = TimeSpan.FromSeconds(2).Ticks;

    internal readonly record struct Stat(string Sha, long Size, long ModifiedTicks, long ReadAtTicks)
    {
        public bool Trusted(string sha, long size, long modifiedTicks) =>
            Sha == sha && Size == size && ModifiedTicks == modifiedTicks && ModifiedTicks < ReadAtTicks - RacyWindowTicks;
    }

    readonly Dictionary<string, Stat> _entries = new(StringComparer.OrdinalIgnoreCase);

    public int Count => _entries.Count;

    public bool TryGet(string gitPath, out Stat stat) => _entries.TryGetValue(gitPath, out stat);

    public void Set(string gitPath, Stat stat) => _entries[gitPath] = stat;

    public static FileStats Load(string path, ILogger logger)
    {
        var stats = new FileStats();
        try
        {
            if (!File.Exists(path)) return stats;
            foreach (var line in File.ReadLines(path))
            {
                var parts = line.Split(new[] { '\t' }, 5);
                if (parts.Length != 5
                    || !long.TryParse(parts[1], out var size)
                    || !long.TryParse(parts[2], out var modified)
                    || !long.TryParse(parts[3], out var readAt))
                    continue;
                stats._entries[parts[4]] = new Stat(parts[0], size, modified, readAt);
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug("[Checkpoint] Could not read the file stats ({Msg}); every file will be read", ex.Message);
            stats._entries.Clear();
        }
        return stats;
    }

    /// <summary>Writes through a temporary file, so a reader never sees half a file. A failure only costs reads next time.</summary>
    public void Save(string path, ILogger logger)
    {
        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var writer = new StreamWriter(temp))
            {
                foreach (var pair in _entries)
                    writer.Write($"{pair.Value.Sha}\t{pair.Value.Size}\t{pair.Value.ModifiedTicks}\t{pair.Value.ReadAtTicks}\t{pair.Key}\n");
            }
            if (File.Exists(path)) File.Replace(temp, path, null);
            else File.Move(temp, path);
        }
        catch (Exception ex)
        {
            logger.LogDebug("[Checkpoint] Could not write the file stats: {Msg}", ex.Message);
            try { File.Delete(temp); } catch (Exception) { /* best effort */ }
        }
    }
}

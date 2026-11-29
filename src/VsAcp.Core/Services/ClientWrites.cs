using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;

namespace VsAcp.Core.Services;

/// <summary>
/// What an Undo in this chat's pending list put on disk (by file, or that it deleted the file), until the next turn
/// starts. The workspace scan compares with the turn checkpoint, and an Undo can put back an original older than that
/// checkpoint (a change from an earlier turn): without this the turn-end scan would list the Undo itself as a change.
/// </summary>
public sealed class ClientWrites
{
    const long MaxBytes = 10 * 1024 * 1024;

    // The git blob id of what was written, or null when the file was deleted.
    readonly ConcurrentDictionary<string, string?> _written = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>An Undo wrote <paramref name="content"/> to the file (null = it deleted the file).</summary>
    public void Wrote(string path, byte[]? content) => _written[Canonical(path)] = content is null ? null : GitBlobId(content);

    /// <summary>The editor saved the file after an Undo: records what the file holds now. A file over 10 MB is not recorded.</summary>
    public void RecordCurrent(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length <= MaxBytes) Wrote(path, File.ReadAllBytes(path));
        }
        catch (Exception)
        {
            // Unreadable now: the scan then simply lists it.
        }
    }

    /// <summary>Whether the file still holds exactly what an Undo left (or is still gone after an Undo deleted it).</summary>
    public bool IsUnchanged(string path)
    {
        var key = Canonical(path);
        if (!_written.TryGetValue(key, out var sha)) return false;
        try
        {
            var info = new FileInfo(key);
            return sha is null
                ? !info.Exists
                : info.Exists && info.Length <= MaxBytes && GitBlobId(File.ReadAllBytes(key)) == sha;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>A turn starts: its checkpoint holds what the Undos wrote.</summary>
    public void Clear() => _written.Clear();

    static string Canonical(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception) { return path; }
    }

    /// <summary>The git blob id of <paramref name="content"/>.</summary>
    public static string GitBlobId(byte[] content)
    {
        using var sha1 = SHA1.Create();
        var header = Encoding.ASCII.GetBytes($"blob {content.Length}\0");
        sha1.TransformBlock(header, 0, header.Length, null, 0);
        sha1.TransformFinalBlock(content, 0, content.Length);
        var sb = new StringBuilder(40);
        foreach (var b in sha1.Hash!) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }
}

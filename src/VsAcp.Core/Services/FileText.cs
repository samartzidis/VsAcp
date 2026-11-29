using System.Text;

namespace VsAcp.Core.Services;

/// <summary>
/// A file's content both as text and as the bytes that go back to disk, so writing an original back (Undo in the
/// pending list) restores the file exactly: its byte order mark, its UTF-16, and even bytes that are not valid UTF-8,
/// as long as the text was not changed (<see cref="WithText"/>).
/// </summary>
public sealed class FileText
{
    static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>The text, decoded the way <see cref="File.ReadAllText(string)"/> decodes a file (so the two compare).</summary>
    public string Text { get; }

    /// <summary>The encoding found from the byte order mark (UTF-8 without one when there is none).</summary>
    public Encoding Encoding { get; }

    /// <summary>What writing this content puts on disk.</summary>
    public byte[] Bytes { get; }

    FileText(string text, Encoding encoding, byte[] bytes)
    {
        Text = text;
        Encoding = encoding;
        Bytes = bytes;
    }

    public static readonly FileText Empty = new("", Utf8NoBom, Array.Empty<byte>());

    /// <summary>The content of a file read as bytes.</summary>
    public static FileText Decode(byte[] bytes)
    {
        using var reader = new StreamReader(new MemoryStream(bytes, writable: false), Utf8NoBom, detectEncodingFromByteOrderMarks: true);
        var text = reader.ReadToEnd();
        return new FileText(text, reader.CurrentEncoding, bytes);
    }

    /// <summary>Text whose bytes are unknown: written as UTF-8 without a byte order mark.</summary>
    public static FileText FromText(string text) => new(text, Utf8NoBom, Utf8NoBom.GetBytes(text));

    /// <summary>
    /// Other text in the same encoding (a kept hunk changed the original). Unchanged text keeps the exact bytes; text
    /// from a file that was not valid in its encoding is written in that encoding, so those bytes are not kept.
    /// </summary>
    public FileText WithText(string text)
    {
        if (string.Equals(text, Text, StringComparison.Ordinal)) return this;
        var preamble = Encoding.GetPreamble();
        var body = Encoding.GetBytes(text);
        var bytes = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, bytes, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, bytes, preamble.Length, body.Length);
        return new FileText(text, Encoding, bytes);
    }
}

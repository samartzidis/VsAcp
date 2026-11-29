namespace VsAcp.Core.Services;

/// <summary>
/// One changed region between two versions of a file, in whole lines (0-based): <see cref="OldCount"/> lines of
/// the original from <see cref="OldStart"/> became <see cref="NewCount"/> lines of the current text from
/// <see cref="NewStart"/>. A count of 0 is a pure insertion or deletion at that position.
/// </summary>
public sealed class LineHunk
{
    public int OldStart { get; init; }
    public int OldCount { get; init; }
    public int NewStart { get; init; }
    public int NewCount { get; init; }

    /// <summary>The original lines this hunk replaced, without line endings (what an Undo brings back).</summary>
    public IReadOnlyList<string> DeletedLines { get; init; } = Array.Empty<string>();
}

/// <summary>A text replacement in the current text: <see cref="Length"/> characters from <see cref="Start"/> become <see cref="Text"/>.</summary>
public readonly record struct TextReplacement(int Start, int Length, string Text);

/// <summary>
/// Line diff for the pending-changes list and the editor's inline diff, plus keeping or undoing one hunk.
/// <para>
/// Lines are split the way the editor counts them (<c>\r\n</c>, <c>\n</c>, <c>\r</c>) so hunk line numbers index
/// straight into an editor snapshot. Lines are compared without their endings, so converting a file's line endings
/// is not a change; the one exception is a last line without an ending, which differs from the same text with one
/// (otherwise adding or removing the final newline could not be kept or undone exactly). Keeping or undoing a hunk
/// copies whole lines, endings included, from the side they come from.
/// </para>
/// </summary>
public static class LineDiff
{
    /// <summary>
    /// The most work (steps of the search, roughly the lines involved times the number of changed lines) one
    /// <see cref="Compute"/> may do. A region still undecided when it runs out is reported as one changed block; the
    /// result is still a correct diff, only coarser there.
    /// </summary>
    public const long DefaultMaxEditCost = 2_000_000;

    /// <summary>
    /// The hunks between two texts: a minimal line diff (the Myers O(ND) algorithm, in linear space), so changes far
    /// apart in a large file stay separate hunks.
    /// </summary>
    public static IReadOnlyList<LineHunk> Compute(string original, string current, long maxEditCost = DefaultMaxEditCost)
    {
        var a = Lines.Split(original);
        var b = Lines.Split(current);

        // Lines become numbers, so comparing two is one integer compare.
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        var x = Intern(a, ids);
        var y = Intern(b, ids);
        var matchedA = new bool[x.Length];
        var matchedB = new bool[y.Length];
        MatchLines(x, y, matchedA, matchedB, new Budget(maxEditCost));

        // The k-th matched line of one text pairs with the k-th of the other; each run of unmatched lines between
        // two pairs is one hunk.
        var hunks = new List<LineHunk>();
        int i = 0, j = 0;
        while (i < x.Length || j < y.Length)
        {
            if (i < x.Length && j < y.Length && matchedA[i] && matchedB[j])
            {
                i++;
                j++;
                continue;
            }
            int oldStart = i, newStart = j;
            while (i < x.Length && !matchedA[i]) i++;
            while (j < y.Length && !matchedB[j]) j++;
            hunks.Add(Hunk(a, oldStart, i - oldStart, newStart, j - newStart));
        }
        return hunks;
    }

    static int[] Intern(Lines lines, Dictionary<string, int> ids)
    {
        var result = new int[lines.Count];
        for (int i = 0; i < result.Length; i++)
        {
            var key = lines.Key(i);
            if (!ids.TryGetValue(key, out var id)) ids[key] = id = ids.Count;
            result[i] = id;
        }
        return result;
    }

    sealed class Budget
    {
        long _remaining;
        public Budget(long remaining) => _remaining = remaining;
        public bool Take(long amount) => (_remaining -= amount) >= 0;
    }

    /// <summary>
    /// Marks the lines of a longest common subsequence of <paramref name="x"/> and <paramref name="y"/>: trims the
    /// common start and end of each region, splits what is left at its middle snake and goes on with both halves.
    /// A work list instead of recursion, so a long diff cannot overflow the stack.
    /// </summary>
    static void MatchLines(int[] x, int[] y, bool[] matchedA, bool[] matchedB, Budget budget)
    {
        var regions = new Stack<(int ALo, int AHi, int BLo, int BHi)>();
        regions.Push((0, x.Length, 0, y.Length));
        var wholeMiddle = true;
        while (regions.Count > 0)
        {
            var (aLo, aHi, bLo, bHi) = regions.Pop();
            while (aLo < aHi && bLo < bHi && x[aLo] == y[bLo])
            {
                matchedA[aLo++] = true;
                matchedB[bLo++] = true;
            }
            while (aLo < aHi && bLo < bHi && x[aHi - 1] == y[bHi - 1])
            {
                matchedA[--aHi] = true;
                matchedB[--bHi] = true;
            }
            if (aLo == aHi || bLo == bHi) continue;

            // Nothing in common (a rewritten file): no search needed, the whole middle is one changed block. Checked
            // only for the whole middle, where the search would be longest; smaller regions find out within budget.
            if (wholeMiddle && !ShareALine(x, aLo, aHi, y, bLo, bHi)) continue;
            wholeMiddle = false;

            // No split (nothing in common, or out of budget): the whole region stays one changed block.
            if (!MiddleSnake(x, aLo, aHi, y, bLo, bHi, budget, out var splitA, out var splitB)) continue;
            regions.Push((aLo, splitA, bLo, splitB));
            regions.Push((splitA, aHi, splitB, bHi));
        }
    }

    static bool ShareALine(int[] x, int aLo, int aHi, int[] y, int bLo, int bHi)
    {
        var inB = new HashSet<int>();
        for (int j = bLo; j < bHi; j++) inB.Add(y[j]);
        for (int i = aLo; i < aHi; i++)
            if (inB.Contains(x[i])) return true;
        return false;
    }

    /// <summary>
    /// The Myers bisection: walks the shortest edit paths from both ends of the region at once and returns the point
    /// where they meet. False when the region has no line in common, or when <paramref name="budget"/> runs out.
    /// </summary>
    static bool MiddleSnake(int[] x, int aLo, int aHi, int[] y, int bLo, int bHi, Budget budget, out int splitA, out int splitB)
    {
        splitA = splitB = 0;
        int n = aHi - aLo, m = bHi - bLo;
        int maxD = (n + m + 1) / 2;
        int offset = maxD + 1, length = 2 * maxD + 3;
        var forward = new int[length];
        var reverse = new int[length];
        for (int i = 0; i < length; i++) forward[i] = reverse[i] = -1;
        forward[offset + 1] = 0;
        reverse[offset + 1] = 0;

        int delta = n - m;
        bool checkInForward = (delta & 1) != 0;
        int kForwardStart = 0, kForwardEnd = 0, kReverseStart = 0, kReverseEnd = 0;

        for (int d = 0; d < maxD; d++)
        {
            if (!budget.Take(2 * d + 2)) return false;

            for (int k = -d + kForwardStart; k <= d - kForwardEnd; k += 2)
            {
                int ko = offset + k;
                int x1 = k == -d || (k != d && forward[ko - 1] < forward[ko + 1]) ? forward[ko + 1] : forward[ko - 1] + 1;
                int y1 = x1 - k;
                int snakeStart = x1;
                while (x1 < n && y1 < m && x[aLo + x1] == y[bLo + y1])
                {
                    x1++;
                    y1++;
                }
                if (!budget.Take(x1 - snakeStart)) return false;
                forward[ko] = x1;
                if (x1 > n) kForwardEnd += 2;        // ran off the right edge
                else if (y1 > m) kForwardStart += 2; // ran off the bottom edge
                else if (checkInForward)
                {
                    int ro = offset + delta - k;
                    if (ro >= 0 && ro < length && reverse[ro] != -1 && x1 >= n - reverse[ro])
                        return Split(aLo + x1, bLo + y1, aLo, aHi, bLo, bHi, out splitA, out splitB);
                }
            }

            for (int k = -d + kReverseStart; k <= d - kReverseEnd; k += 2)
            {
                int ko = offset + k;
                int x2 = k == -d || (k != d && reverse[ko - 1] < reverse[ko + 1]) ? reverse[ko + 1] : reverse[ko - 1] + 1;
                int y2 = x2 - k;
                int snakeStart = x2;
                while (x2 < n && y2 < m && x[aLo + n - x2 - 1] == y[bLo + m - y2 - 1])
                {
                    x2++;
                    y2++;
                }
                if (!budget.Take(x2 - snakeStart)) return false;
                reverse[ko] = x2;
                if (x2 > n) kReverseEnd += 2;
                else if (y2 > m) kReverseStart += 2;
                else if (!checkInForward)
                {
                    int fo = offset + delta - k;
                    if (fo >= 0 && fo < length && forward[fo] != -1)
                    {
                        int x1 = forward[fo];
                        int y1 = x1 - (fo - offset);
                        if (x1 >= n - x2)
                            return Split(aLo + x1, bLo + y1, aLo, aHi, bLo, bHi, out splitA, out splitB);
                    }
                }
            }
        }
        return false;
    }

    // A split at a corner of the region would hand the same region back: treat it as no split, so the work list ends.
    static bool Split(int atA, int atB, int aLo, int aHi, int bLo, int bHi, out int splitA, out int splitB)
    {
        splitA = atA;
        splitB = atB;
        return !((atA == aLo && atB == bLo) || (atA == aHi && atB == bHi));
    }

    /// <summary>The original with <paramref name="hunk"/> applied: keeping it makes it part of the starting point, so it is no longer a change.</summary>
    public static string KeepHunk(string original, string current, LineHunk hunk)
    {
        var a = Lines.Split(original);
        var b = Lines.Split(current);
        Check(a, b, hunk);
        return a.Join(0, hunk.OldStart) + b.Join(hunk.NewStart, hunk.NewCount) + a.Join(hunk.OldStart + hunk.OldCount, a.Count - hunk.OldStart - hunk.OldCount);
    }

    /// <summary>The edit to <paramref name="current"/> that puts the original lines of <paramref name="hunk"/> back.</summary>
    public static TextReplacement UndoEdit(string original, string current, LineHunk hunk)
    {
        var a = Lines.Split(original);
        var b = Lines.Split(current);
        Check(a, b, hunk);
        return new TextReplacement(b.Offset(hunk.NewStart), b.Join(hunk.NewStart, hunk.NewCount).Length, a.Join(hunk.OldStart, hunk.OldCount));
    }

    /// <summary><paramref name="current"/> with the original lines of <paramref name="hunk"/> put back.</summary>
    public static string UndoHunk(string original, string current, LineHunk hunk)
    {
        var edit = UndoEdit(original, current, hunk);
        return current.Substring(0, edit.Start) + edit.Text + current.Substring(edit.Start + edit.Length);
    }

    static LineHunk Hunk(Lines a, int oldStart, int oldCount, int newStart, int newCount)
    {
        var deleted = new string[oldCount];
        for (int i = 0; i < oldCount; i++) deleted[i] = a.Content(oldStart + i);
        return new LineHunk { OldStart = oldStart, OldCount = oldCount, NewStart = newStart, NewCount = newCount, DeletedLines = deleted };
    }

    static void Check(Lines a, Lines b, LineHunk hunk)
    {
        if (hunk.OldStart < 0 || hunk.OldCount < 0 || hunk.OldStart + hunk.OldCount > a.Count
            || hunk.NewStart < 0 || hunk.NewCount < 0 || hunk.NewStart + hunk.NewCount > b.Count)
            throw new ArgumentException("The hunk does not belong to these texts.", nameof(hunk));
    }

    /// <summary>A text cut into lines, each with its own line ending (the last one may have none).</summary>
    sealed class Lines
    {
        readonly string _text;
        readonly List<int> _starts = new();   // start of each line, plus the text length at the end
        readonly List<int> _contentEnds = new(); // end of each line's text, before its line ending

        Lines(string text) => _text = text;

        public int Count => _contentEnds.Count;

        public static Lines Split(string text)
        {
            var lines = new Lines(text);
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c != '\n' && c != '\r') continue;
                lines._starts.Add(start);
                lines._contentEnds.Add(i);
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                start = i + 1;
            }
            if (start < text.Length)
            {
                lines._starts.Add(start);
                lines._contentEnds.Add(text.Length);
            }
            lines._starts.Add(text.Length);
            return lines;
        }

        public string Content(int line) => _text.Substring(_starts[line], _contentEnds[line] - _starts[line]);

        /// <summary>What lines are compared by: the text without its ending, marked when it is a last line with no ending.</summary>
        public string Key(int line)
        {
            var content = Content(line);
            return _contentEnds[line] == _text.Length ? content + "\0<no line ending>" : content;
        }

        public int Offset(int line) => _starts[line];

        /// <summary>Lines <paramref name="first"/> .. <paramref name="first"/> + <paramref name="count"/> - 1, endings included.</summary>
        public string Join(int first, int count) => _text.Substring(_starts[first], _starts[first + count] - _starts[first]);
    }
}

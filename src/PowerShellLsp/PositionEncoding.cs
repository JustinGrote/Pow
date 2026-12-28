using System.Text;

internal enum PositionEncoding
{
    Utf16,
    Utf8,
    Utf32,
}

internal static class PositionEncodings
{
    internal static PositionEncoding Select(string[]? preferences)
    {
        foreach (var preference in preferences ?? [])
        {
            switch (preference)
            {
                case "utf-8": return PositionEncoding.Utf8;
                case "utf-16": return PositionEncoding.Utf16;
                case "utf-32": return PositionEncoding.Utf32;
            }
        }

        return PositionEncoding.Utf16;
    }

    internal static string Name(PositionEncoding encoding) => encoding switch
    {
        PositionEncoding.Utf8 => "utf-8",
        PositionEncoding.Utf32 => "utf-32",
        _ => "utf-16",
    };
}

// Index sparse scalar boundaries so conversion never needs to scan a whole long line.
// The UTF-16 path and text with identical widths need no index.
internal sealed class PositionMap(string text, PositionEncoding encoding, PositionMap.Checkpoint[] checkpoints)
{
    private const int CheckpointInterval = 64;

    internal static PositionMap? Create(string text, PositionEncoding encoding)
    {
        if (encoding == PositionEncoding.Utf16)
            return null;

        List<Checkpoint>? points = null;
        int encoded = 0;
        for (int offset = 0; offset < text.Length;)
        {
            int width = ScalarWidth(text, offset, encoding, out int utf16Width);
            if (points is null && width != utf16Width)
                points = [new(offset, encoded)];
            else if (points is not null && offset - points[^1].Utf16 >= CheckpointInterval)
                points.Add(new(offset, encoded));

            offset += utf16Width;
            encoded += width;
        }

        return points is null ? null : new(text, encoding, [.. points]);
    }

    internal int ToEncoded(int offset)
    {
        var (utf16, encoded) = FindCheckpoint(offset, fromUtf16: true);
        for (; utf16 < offset;)
        {
            int width = ScalarWidth(text, utf16, encoding, out int utf16Width);
            if (utf16 + utf16Width > offset)
                break; // An internal offset inside a surrogate pair maps to the scalar start.
            utf16 += utf16Width;
            encoded += width;
        }

        return encoded;
    }

    internal int ToUtf16(int offset)
    {
        var (utf16, encoded) = FindCheckpoint(offset, fromUtf16: false);
        for (; encoded < offset;)
        {
            encoded += ScalarWidth(text, utf16, encoding, out int utf16Width);
            utf16 += utf16Width;
        }

        if (encoded != offset)
            throw new ArgumentException("Position is inside a Unicode character.");

        return utf16;
    }

    private Checkpoint FindCheckpoint(int offset, bool fromUtf16)
    {
        if (offset < checkpoints[0].Utf16)
            return new(offset, offset);

        int low = 0, high = checkpoints.Length;
        while (low + 1 < high)
        {
            int middle = low + (high - low) / 2;
            var candidate = checkpoints[middle];
            if ((fromUtf16 ? candidate.Utf16 : candidate.Encoded) <= offset)
                low = middle;
            else
                high = middle;
        }

        return checkpoints[low];
    }

    private static int ScalarWidth(string text, int offset, PositionEncoding encoding, out int utf16Width)
    {
        char ch = text[offset];
        if (ch <= '\x7f')
        {
            utf16Width = 1;
            return 1;
        }

        if (offset + 1 < text.Length && Rune.TryCreate(ch, text[offset + 1], out var pair))
        {
            utf16Width = 2;
            return encoding == PositionEncoding.Utf8 ? pair.Utf8SequenceLength : 1;
        }

        utf16Width = 1;
        var rune = Rune.TryCreate(ch, out var scalar) ? scalar : Rune.ReplacementChar;
        return encoding == PositionEncoding.Utf8 ? rune.Utf8SequenceLength : 1;
    }

    internal readonly record struct Checkpoint(int Utf16, int Encoded);
}

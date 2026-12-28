using PowerShellLsp.Worker;

public sealed class TextSnapshotTests
{
    [Fact]
    public void RangesAreUtf16AndChangesAreAppliedInSequence()
    {
        var original = new TextSnapshot(1, "'\U0001f600'\r\nfunction Old {\r\n}\r\n");
        var changed = TextSnapshot.Apply(original, 2,
        [
            new(new(new(0, 1), new(0, 3)), "ab\ncd"),
            new(new(new(2, 9), new(2, 12)), "New"),
        ]);

        Assert.Equal("'ab\ncd'\r\nfunction New {\r\n}\r\n", changed.Text);
        Assert.Equal(new LspRange(new(2, 0), new(3, 1)), changed.Range(9, 26));
        Assert.Contains("Old", original.Text);
    }

    [Fact]
    public void ReversedChangeCannotCorruptSnapshot()
    {
        var original = new TextSnapshot(1, "abc");
        Assert.Throws<ArgumentException>(() => TextSnapshot.Apply(original, 2,
            [new(new(new(0, 3), new(0, 1)), "")]));
        Assert.Equal("abc", original.Text);
    }

    [Theory]
    [InlineData("utf-8", 3, 7, 10, 5, 3)]
    [InlineData("utf-16", 2, 4, 5, 3, 1)]
    [InlineData("utf-32", 2, 3, 4, 2, 1)]
    public void CoordinatesRoundTripAcrossScalarsAndLineEndings(string name,
        int astralStart, int astralEnd, int firstEnd, int secondEnd, int thirdEnd)
    {
        var encoding = PositionEncodings.Select([name]);
        var snapshot = new TextSnapshot(1, "Aé😀中\r\nz😀\r끝\n", encoding);
        foreach (var (offset, line, column) in new[]
        {
            (0, 0, 0), (1, 0, 1), (2, 0, astralStart), (4, 0, astralEnd), (5, 0, firstEnd),
            (7, 1, 0), (10, 1, secondEnd), (11, 2, 0), (12, 2, thirdEnd), (13, 3, 0),
        })
        {
            var position = new Position(line, column);
            Assert.Equal(position, snapshot.Range(offset, offset).Start);
            Assert.Equal(offset, snapshot.OffsetAt(position));
        }

        Assert.Equal(new Position(0, firstEnd), snapshot.Range(6, 6).Start);
        Assert.Equal(5, snapshot.OffsetAt(new(0, int.MaxValue)));
        Assert.Equal(13, snapshot.OffsetAt(new(3, 9)));
        Assert.Throws<ArgumentException>(() => snapshot.OffsetAt(new(0, -1)));
        Assert.Throws<ArgumentException>(() => snapshot.OffsetAt(new(4, 0)));
        Assert.Equal(new Position(0, encoding == PositionEncoding.Utf16 ? 3 : astralStart), snapshot.Range(3, 3).Start);
        if (encoding == PositionEncoding.Utf8)
        {
            Assert.Throws<ArgumentException>(() => snapshot.OffsetAt(new(0, 2)));
            Assert.Throws<ArgumentException>(() => snapshot.OffsetAt(new(0, 4)));
        }
    }

    [Fact]
    public void Utf8EditsUseNewLineAndScalarBoundariesAfterEachChange()
    {
        var original = new TextSnapshot(1, "abé😀z\r\nlast", PositionEncoding.Utf8);
        var changed = TextSnapshot.Apply(original, 2,
        [
            new(new(new(0, 2), new(0, 8)), "中\r\n😀"),
            new(new(new(1, 4), new(2, 2)), "x"),
        ]);
        Assert.Equal("ab中\r\n😀xst", changed.Text);
        Assert.Equal(new LspRange(new(1, 4), new(1, 7)), changed.Range(7, 10));
        Assert.Equal("abé😀z\r\nlast", original.Text);
    }

    [Theory]
    [InlineData("utf-8", 2, 4)]
    [InlineData("utf-16", 1, 2)]
    [InlineData("utf-32", 1, 1)]
    public void TokensClipAndSplitUsingNegotiatedWidths(string name, int bmpWidth, int astralWidth)
    {
        var snapshot = new TextSnapshot(1, "xé😀\r\nä😀z", PositionEncodings.Select([name]));
        var kind = HighlightKind.String;
        Highlight[] highlights = [new(1, 7, kind), new(7, 10, kind)];
        Assert.Equal([0, 1, bmpWidth + astralWidth, (int)kind, 0, 1, 0, bmpWidth, (int)kind, 0,
            0, bmpWidth, astralWidth + 1, (int)kind, 0], snapshot.EncodeHighlights(highlights));
        Assert.Equal([0, 1 + bmpWidth, astralWidth, (int)kind, 0],
            snapshot.EncodeHighlights(highlights, 2, 4));
    }

    [Fact]
    public void Utf8CheckpointsDoNotSplitScalarsOrMiscountFromLaterLines()
    {
        var snapshot = new TextSnapshot(1, "é" + new string('a', 62) + "😀\r\n" +
            new string('x', 129) + "中文!😀z", PositionEncoding.Utf8);
        Assert.Equal(new Position(0, 64), snapshot.Range(64, 64).Start);
        Assert.Equal(63, snapshot.OffsetAt(new(0, 64)));
        Assert.Equal(65, snapshot.OffsetAt(new(0, 68)));
        Assert.Equal(new LspRange(new(1, 135), new(1, 140)), snapshot.Range(198, 201));
        Assert.Equal(201, snapshot.OffsetAt(new(1, 140)));
    }
}

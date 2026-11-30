using TokenMonitor.Providers.Cli;

namespace TokenMonitor.Tests.Cli;

public class TerminalScreenTests
{
    [Fact]
    public void CursorForward_InsertsGapBetweenWords()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("Accessing[1Cworkspace:");

        Assert.Equal("Accessing workspace:", screen.Render());
    }

    [Fact]
    public void AbsolutePositioning_PlacesTextAtRowAndColumn()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("[3;2Hhi");

        var lines = screen.Render().Split('\n');
        Assert.Equal(3, lines.Length);
        Assert.Equal(" hi", lines[2]);
    }

    [Fact]
    public void OscBeyondCap_InSingleWrite_TextAfterTerminatorRenders()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("\u001b]0;" + new string('a', 5000) + "\u001b\\hello");

        Assert.Equal("hello", screen.Render());
    }

    [Fact]
    public void OscBeyondCap_AcrossChunks_BodyIsDiscardedUntilTerminator()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("\u001b]8;;");
        for (var n = 0; n < 6; n++)
            screen.Write(new string('A', 1000));
        screen.Write("\n> /usage\n\u001b");
        screen.Write("\\hello");

        Assert.Equal("hello", screen.Render());
    }

    [Fact]
    public void CsiBeyondCap_AcrossChunks_IsDiscardedUntilFinalByte()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("\u001b[" + new string('1', 5000));
        screen.Write(new string('1', 100) + "mok");

        Assert.Equal("ok", screen.Render());
    }

    [Fact]
    public void OscSplitAcrossWrites_WithinCap_StillCompletes()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("\u001b]0;" + new string('a', 3000));
        screen.Write(new string('a', 500) + "\u0007ok");

        Assert.Equal("ok", screen.Render());
    }

    [Fact]
    public void IncrementalWrites_MatchSingleWrite()
    {
        const string input = "Line1\r\n\u001b[2CIndent\u001b[1;1HX\u001b[38;2;1;2;3mred\u001b[m\r\nend";
        var whole = new TerminalScreen(20, 5);
        whole.Write(input);

        var chunked = new TerminalScreen(20, 5);
        foreach (var ch in input)
            chunked.Write(ch.ToString());

        Assert.Equal(whole.Render(), chunked.Render());
    }

    [Fact]
    public void EscapeSequence_SplitAcrossWriteCalls_StillRenders()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("a[1");
        screen.Write("Cb");

        Assert.Equal("a b", screen.Render());
    }

    [Fact]
    public void CarriageReturn_OverwritesFromStartOfLine()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("abc\rX");

        Assert.Equal("Xbc", screen.Render());
    }

    [Fact]
    public void EraseDisplay_ClearsWholeScreen()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("hello[2J");

        Assert.Equal(string.Empty, screen.Render());
    }

    [Fact]
    public void EraseLine_ClearsFromCursorToEndOfLine()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("hello\rhe[K");

        Assert.Equal("he", screen.Render());
    }

    [Fact]
    public void LineFeed_OnLastRow_ScrollsScreenUp()
    {
        var screen = new TerminalScreen(20, 3);

        screen.Write("line1\r\nline2\r\nline3\r\nline4");

        Assert.Equal("line2\nline3\nline4", screen.Render());
    }

    [Fact]
    public void PrintableText_WrapsAtColumnLimit()
    {
        var screen = new TerminalScreen(5, 3);

        screen.Write("abcdefg");

        Assert.Equal("abcde\nfg", screen.Render());
    }

    [Fact]
    public void SgrColorSequence_EmitsNoLiteralCharacters()
    {
        var screen = new TerminalScreen(20, 5);

        screen.Write("[38;2;255;193;7mred[m");

        Assert.Equal("red", screen.Render());
    }
}

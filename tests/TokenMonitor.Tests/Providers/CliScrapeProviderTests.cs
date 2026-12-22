using System.Text.RegularExpressions;
using TokenMonitor.Core;
using TokenMonitor.Providers.Cli;
using TokenMonitor.Tests.TestSupport;

namespace TokenMonitor.Tests.Providers;

public class CliScrapeProviderTests
{
    private const string CodexNormalStartup = "OpenAI Codex (v0.153.4)\n\n› Ask Codex to do anything";

    private static string ReadCodexFixture() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "codex-status.screen.txt"));

    [Fact]
    public async Task GetUsageAsync_ParsesScreen_AndSendsUsageCommandThenEnter()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(CodexNormalStartup, ReadCodexFixture());
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Snapshots!.Count);
        Assert.Equal(["/status", "\r"], session.Writes);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_AbortsWithoutSendingKeys_WhenTrustPromptDetected()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession("Do you trust the files in this folder?\n1. Yes\n2. No", string.Empty);
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.StartsWith("claude 폴더 신뢰 필요", result.Message);
        Assert.Contains(tempDirectory.Path, result.Message);
        Assert.Empty(session.Writes);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenPromptAppearsAfterTypingCommand()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(CodexNormalStartup, ReadCodexFixture())
        {
            TypedScreen = "Do you trust the files in this folder?\n1. Yes\n2. No",
        };
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.StartsWith("codex 폴더 신뢰 필요", result.Message);
        Assert.Equal(["/status"], session.Writes);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenTypedCommandNotShownAtPrompt()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(CodexNormalStartup, ReadCodexFixture())
        {
            TypedScreen = "Some dialog without an input line\n/status mentioned in text",
        };
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.Equal(["/status"], session.Writes);
        Assert.True(session.Disposed);
    }

    [Theory]
    [InlineData(Tool.Codex, "/status", "› /status extra")]
    [InlineData(Tool.Codex, "/status", "› /status\n› /status   extra")]
    [InlineData(Tool.Claude, "/usage", "────────────\n> /usage extra\n────────────")]
    [InlineData(Tool.Claude, "/usage", "╭────╮\n│ > /usage extra │\n╰────╯")]
    [InlineData(Tool.Claude, "/usage", "────────────\n> /usage\n────────────\n> /usage extra")]
    [InlineData(Tool.Claude, "/usage", "────────────\n> /usage\n────────────\n> /usage   extra")]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenTypedCommandHasExtraText(Tool tool, string command, string typedScreen)
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession("startup", string.Empty) { TypedScreen = typedScreen };
        var provider = new CliScrapeProvider(tool, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.Equal([command], session.Writes);
    }

    [Fact]
    public async Task GetUsageAsync_SendsEnter_WhenCommandShownInBoxedClaudePrompt()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession("claude startup", ReadClaudeFixture())
        {
            TypedScreen = "╭────╮\n│ > /usage                │\n╰────╯",
        };
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(["/usage", "\r"], session.Writes);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenCodexTrustDialogShownWithTypedStatusLine()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(CodexNormalStartup, ReadCodexFixture())
        {
            TypedScreen = "Do you trust the contents of this directory?\n\n1. Yes, continue\n2. No, quit\n\nPress enter to continue\n› /status",
        };
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain("\r", session.Writes);
        Assert.Equal(["/status"], session.Writes);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenBypassPermissionsDialogShownWithTypedUsageLine()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession("claude startup", ReadClaudeFixture())
        {
            TypedScreen = "WARNING: Claude Code running in Bypass Permissions mode\n\n❯ 1. No, exit\n  2. Yes, I accept\n\n> /usage",
        };
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.DoesNotContain("\r", session.Writes);
    }

    [Theory]
    [InlineData("Apply changes? (y/n)\n> /usage")]
    [InlineData("Press Enter to confirm\n> /usage")]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenConfirmationTextShown(string typedScreen)
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession("claude startup", ReadClaudeFixture()) { TypedScreen = typedScreen };
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain("\r", session.Writes);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenTypedCommandIsNotBottomMostLine()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession("claude startup", ReadClaudeFixture())
        {
            TypedScreen = "> /usage\nSomething else entirely",
        };
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain("\r", session.Writes);
    }

    [Theory]
    [InlineData("claude-usage.screen.txt", "> /usage")]
    [InlineData("codex-status-v0.157.1-120.screen.txt", "› /status")]
    public async Task GetUsageAsync_SendsEnter_WhenTypedScreenIsRealFixtureWithComposerLine(string fixture, string composer)
    {
        using var tempDirectory = new TempDirectory();
        var text = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", fixture));
        var tool = composer.Contains("/usage") ? Tool.Claude : Tool.Codex;
        var session = new FakeCliSession("startup", text) { TypedScreen = text.TrimEnd() + "\n" + composer };
        var provider = new CliScrapeProvider(tool, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(2, session.Writes.Count);
        Assert.Equal("\r", session.Writes[1]);
    }

    [Theory]
    [InlineData("codex-typed.screen.txt", "claude-usage.screen.txt", true)]
    [InlineData("claude-typed.screen.txt", "claude-usage.screen.txt", false)]
    public async Task GetUsageAsync_SendsEnter_WhenTypedScreenIsRecordedRealScreen(string typedFixture, string finalFixture, bool isCodex)
    {
        using var tempDirectory = new TempDirectory();
        var typed = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", typedFixture));
        var final = isCodex ? ReadCodexFixture() : ReadClaudeFixture();
        var session = new FakeCliSession("startup", final) { TypedScreen = typed };
        var provider = new CliScrapeProvider(isCodex ? Tool.Codex : Tool.Claude, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal([isCodex ? "/status" : "/usage", "\r"], session.Writes);
    }

    [Fact]
    public async Task GetUsageAsync_SendsEnter_WhenFirstSuggestionRowIsDifferentCommand_BecauseBoxComposerShowsCommand()
    {
        using var tempDirectory = new TempDirectory();
        var typed = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "claude-typed.screen.txt"));
        var replaced = Regex.Replace(typed, @"(?m)^  > /usage {2,}Show.*$", "  > /usage-credits   Configure usage credits");
        Assert.NotEqual(typed, replaced);
        var session = new FakeCliSession("startup", ReadClaudeFixture()) { TypedScreen = replaced };
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess, result.Message);
        Assert.Equal(["/usage", "\r"], session.Writes);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenBoxComposerShowsDifferentText_EvenIfSuggestionRowMatches()
    {
        using var tempDirectory = new TempDirectory();
        var typed = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "claude-typed.screen.txt"));
        var replaced = Regex.Replace(typed, @"(?m)^>\s/usage$", "> /usag");
        Assert.NotEqual(typed, replaced);
        var session = new FakeCliSession("startup", ReadClaudeFixture()) { TypedScreen = replaced };
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(["/usage"], session.Writes);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotSendEnter_WhenBottomLineIsArbitraryTextAfterComposer()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession("startup", ReadCodexFixture())
        {
            TypedScreen = "› /status\n\nSomething unexpected happened here",
        };
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(["/status"], session.Writes);
    }

    [Fact]
    public async Task GetUsageAsync_WritesEscapeAndFails_WhenDialogAppearsAfterEnter()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(CodexNormalStartup, "Do you trust the contents of this folder?\n1. Yes\n2. No");
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.StartsWith("codex 폴더 신뢰 필요", result.Message);
        Assert.Equal(["/status", "\r", "\u001b"], session.Writes);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_WritesEscapeAndFails_WhenDialogAppearsDuringParseRetry()
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession("Loading usage...", "Do you trust the files in this folder?\n1. Yes\n2. No");
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.StartsWith("claude 폴더 신뢰 필요", result.Message);
        Assert.Equal(["/usage", "\r", "\u001b"], session.Writes);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotLeaveBypassFlag_AfterCancelBypassThrottle()
    {
        using var tempDirectory = new TempDirectory();
        var callCount = 0;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) =>
        {
            callCount++;
            return new FakeCliSession(CodexNormalStartup, ReadCodexFixture());
        }, timeProvider);

        await provider.GetUsageAsync(CancellationToken.None);
        var token = provider.BypassThrottleOnce();
        provider.CancelBypassThrottle(token);
        timeProvider.Now += TimeSpan.FromMinutes(5);
        await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task GetUsageAsync_BlockedWorkdirMessage_NeverSuggestsDeleting()
    {
        using var tempDirectory = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(tempDirectory.Path, ".git"));
        var provider = new CliScrapeProvider(Tool.Claude, Path.Combine(tempDirectory.Path, "workdir"), (_, _) => new FakeCliSession(string.Empty, string.Empty), new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Contains(".git", result.Message);
        Assert.DoesNotContain("삭제", result.Message);
        Assert.Contains("밖의 작업 디렉터리", result.Message);
    }

    [Fact]
    public async Task GetUsageAsync_ReportsUpdateRequired_WithoutSendingKeys_WhenUpdatePromptDetected()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(ReadCodexFixture(), string.Empty);
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.StartsWith("codex 업데이트 필요", result.Message);
        Assert.Empty(session.Writes);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsCachedResult_WithinMinimumInterval_WithoutStartingNewSession()
    {
        using var tempDirectory = new TempDirectory();
        var callCount = 0;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) =>
        {
            callCount++;
            return new FakeCliSession(CodexNormalStartup, ReadCodexFixture());
        }, timeProvider);

        var first = await provider.GetUsageAsync(CancellationToken.None);
        timeProvider.Now += TimeSpan.FromMinutes(5);
        var second = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(1, callCount);
        Assert.True(first.IsSuccess);
        Assert.Same(first, second);

        timeProvider.Now += TimeSpan.FromMinutes(6);
        var third = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(2, callCount);
        Assert.True(third.IsSuccess);
    }

    [Fact]
    public async Task GetUsageAsync_StartsSessionOnce_AfterBypassThrottleOnce_ThenReturnsCachedResult()
    {
        using var tempDirectory = new TempDirectory();
        var callCount = 0;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) =>
        {
            callCount++;
            return new FakeCliSession(CodexNormalStartup, ReadCodexFixture());
        }, timeProvider);

        var first = await provider.GetUsageAsync(CancellationToken.None);
        timeProvider.Now += TimeSpan.FromMinutes(5);
        provider.BypassThrottleOnce();
        var second = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(2, callCount);
        Assert.True(second.IsSuccess);

        timeProvider.Now += TimeSpan.FromMinutes(1);
        var third = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(2, callCount);
        Assert.Same(second, third);
        Assert.True(first.IsSuccess);
    }

    [Fact]
    public async Task GetUsageAsync_RetriesAfterTwoMinutes_FollowingAFailure_ButNotBefore()
    {
        using var tempDirectory = new TempDirectory();
        var callCount = 0;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) =>
        {
            callCount++;
            return new FakeCliSession("Do you trust the files in this folder?\n1. Yes\n2. No", string.Empty);
        }, timeProvider);

        var first = await provider.GetUsageAsync(CancellationToken.None);
        timeProvider.Now += TimeSpan.FromMinutes(1);
        var second = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(1, callCount);
        Assert.False(first.IsSuccess);
        Assert.Same(first, second);

        timeProvider.Now += TimeSpan.FromMinutes(2);
        var third = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(2, callCount);
        Assert.False(third.IsSuccess);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsUnavailableFailure_WhenSessionTimesOut()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(CodexNormalStartup, ReadCodexFixture())
        {
            OnWaitForIdle = _ => throw new OperationCanceledException(),
        };
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsUnavailableFailure_WhenSessionThrowsOnWrite()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(CodexNormalStartup, ReadCodexFixture())
        {
            WriteException = new IOException("pipe broken"),
        };
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_PropagatesCancellation_WhenCallerCancels()
    {
        using var tempDirectory = new TempDirectory();
        var session = new FakeCliSession(CodexNormalStartup, ReadCodexFixture());
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetUsageAsync(cts.Token));
    }

    private static string ReadClaudeFixture() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli", "claude-usage.screen.txt"));

    [Fact]
    public async Task GetUsageAsync_RetriesParse_UntilScreenFinishesLoading()
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession("Loading usage...", "Loading usage...", ReadClaudeFixture());
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Snapshots!.Count);
        Assert.Equal(2, timeProvider.DelayCount);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_ReturnsOriginalFailure_AfterRetryWindow_WhenScreenNeverParses()
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession("Some unrelated screen");
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.InvalidData, result.FailureKind);
        Assert.Equal("No usage sections found in CLI screen", result.Message);
        Assert.Equal(10, timeProvider.DelayCount);
        Assert.True(session.Disposed);
    }

    [Fact]
    public async Task GetUsageAsync_AppendsScreenHint_WhenFailureScreenHasErrorLine()
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession("  Error: failed to load usage (rate limited)  \nEsc to cancel");
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.InvalidData, result.FailureKind);
        Assert.Equal("No usage sections found in CLI screen — 화면: \"Error: failed to load usage (rate limited)\"", result.Message);
    }

    [Fact]
    public async Task GetUsageAsync_TruncatesScreenHint_To80Characters()
    {
        using var tempDirectory = new TempDirectory();
        var longLine = "Error: " + string.Concat(Enumerable.Repeat("ab ", 40)).TrimEnd();
        var session = new SequenceCliSession(longLine);
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        var expectedLine = longLine[..80] + "…";
        Assert.Equal($"No usage sections found in CLI screen — 화면: \"{expectedLine}\"", result.Message);
    }

    [Fact]
    public async Task GetUsageAsync_ScreenHint_SkipsAccountAndEmailLines_AndRedactsTokens()
    {
        using var tempDirectory = new TempDirectory();
        var screen = "Account: someone@example.com — error loading\nfailed for user someone@example.com\nError: auth failed sk-ant-oat01-abcdef0123456789 and ABCDEFGHIJKLMNOPQRSTUV123";
        var session = new SequenceCliSession(screen);
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain("example.com", result.Message);
        Assert.DoesNotContain("sk-ant", result.Message);
        Assert.DoesNotContain("ABCDEFGHIJ", result.Message);
        Assert.Contains("Error: auth failed [redacted] and [redacted]", result.Message);
    }

    [Theory]
    [InlineData("abc123XYZ456 failed", "abc123XYZ456")]
    [InlineData("Zx9Qk failed", "Zx9Qk")]
    [InlineData("failed token Ab%cd~Ef+gh", "Ab%cd~Ef")]
    [InlineData("failed token abc%de~fg", "abc%de~fg")]
    [InlineData("failed token Zx9", "Zx9")]
    [InlineData("failed token qwertyuiopasdfghjklz", "qwertyuiop")]
    [InlineData("failed token ab12 cd34", "ab12")]
    [InlineData("failed token v2.1.285", "2.1.285")]
    public async Task GetUsageAsync_ScreenHint_RedactsSecretFragments(string screen, string secret)
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession(screen);
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.DoesNotContain(secret, result.Message);
        Assert.Contains("[redacted]", result.Message);
    }

    [Fact]
    public async Task GetUsageAsync_ScreenHint_CollapsesConsecutiveRedactions_AndKeepsSmallNumbers()
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession("Error 429: failed ab12 cd34 ef56 end");
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Contains("\"Error 429: failed [redacted] end\"", result.Message);
    }

    [Fact]
    public async Task GetUsageAsync_ScreenHint_KeepsOrdinaryErrorTextReadable()
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession("Error: rate limit reached, Loading… failed, try again");
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.Contains("Error: rate limit reached, Loading… failed, try again", result.Message);
    }

    [Theory]
    [InlineData("CLAUDE.md", false)]
    [InlineData("AGENTS.override.md", false)]
    [InlineData(".git", true)]
    public async Task GetUsageAsync_RefusesToLaunch_WhenParentDirectoryHasProjectConfig(string entry, bool isDirectory)
    {
        using var tempDirectory = new TempDirectory();
        var path = Path.Combine(tempDirectory.Path, entry);
        if (isDirectory)
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            File.WriteAllText(path, "planted");
        }

        var factoryCalls = 0;
        var provider = new CliScrapeProvider(Tool.Claude, Path.Combine(tempDirectory.Path, "a", "workdir"), (_, _) => { factoryCalls++; return new FakeCliSession(string.Empty, string.Empty); }, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.Contains(path, result.Message);
        Assert.Equal(0, factoryCalls);
    }

    [Fact]
    public async Task GetUsageAsync_Launches_WhenParentDirectoryOnlyHasClaudeAndCodexDirectories()
    {
        using var tempDirectory = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(tempDirectory.Path, ".claude"));
        Directory.CreateDirectory(Path.Combine(tempDirectory.Path, ".codex"));
        var session = new FakeCliSession(CodexNormalStartup, ReadCodexFixture());
        var provider = new CliScrapeProvider(Tool.Codex, Path.Combine(tempDirectory.Path, "workdir"), (_, _) => session, new FakeTimeProvider(DateTimeOffset.UtcNow));

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
    }

    [Theory]
    [InlineData("CLAUDE.md", false)]
    [InlineData("CLAUDE.local.md", false)]
    [InlineData("AGENTS.md", false)]
    [InlineData(".mcp.json", false)]
    [InlineData(".claude", true)]
    [InlineData(".codex", true)]
    public async Task GetUsageAsync_RefusesToLaunch_WhenWorkingDirectoryHasProjectConfig(string entry, bool isDirectory)
    {
        using var tempDirectory = new TempDirectory();
        var path = Path.Combine(tempDirectory.Path, entry);
        if (isDirectory)
        {
            Directory.CreateDirectory(path);
        }
        else
        {
            File.WriteAllText(path, "planted");
        }

        var factoryCalls = 0;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => { factoryCalls++; return new FakeCliSession(string.Empty, string.Empty); }, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(UsageFailureKind.Unavailable, result.FailureKind);
        Assert.Contains(entry, result.Message);
        Assert.Equal(0, factoryCalls);
        Assert.True(File.Exists(path) || Directory.Exists(path));
    }

    [Fact]
    public async Task GetUsageAsync_DoesNotAppendScreenHint_WhenNoKeywordMatches()
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession("What's contributing to your limits usage?");
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal("No usage sections found in CLI screen", result.Message);
    }

    [Fact]
    public async Task GetUsageAsync_PropagatesCancellation_WhenCallerCancelsDuringParseRetry()
    {
        using var tempDirectory = new TempDirectory();
        using var cts = new CancellationTokenSource();
        var session = new SequenceCliSession("Loading usage...") { OnRender = renderCount => { if (renderCount == 2) { cts.Cancel(); } } };
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => session, timeProvider);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.GetUsageAsync(cts.Token));
        Assert.True(session.Disposed);
    }

    [Theory]
    [InlineData(Tool.Claude, "Current session\n50% used\nResets 1am (Asia/Seoul)")]
    [InlineData(Tool.Codex, "│  5h limit:             [██████░░░░░░░░░░░░░░] 31% left (resets 6:16 PM) │")]
    public async Task GetUsageAsync_KeepsRetrying_WhenScreenShowsOnlyFiveHourSection(Tool tool, string partial)
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession(partial, tool == Tool.Claude ? ReadClaudeFixture() : ReadCodexFixture());
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(tool, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.Snapshots!.Count);
        Assert.Contains(result.Snapshots, s => s.Window == UsageWindow.Weekly);
        Assert.Equal(1, timeProvider.DelayCount);
    }

    [Theory]
    [InlineData(Tool.Claude, "Current session\n50% used\nResets 1am (Asia/Seoul)", false)]
    [InlineData(Tool.Codex, "│  5h limit:             [██████░░░░░░░░░░░░░░] 31% left (resets 6:16 PM) │", false)]
    [InlineData(Tool.Codex, "│  5h limit:             [██████░░░░░░░░░░░░░░] 31% left (resets 6:16 PM) │", true)]
    public async Task GetUsageAsync_PreservesPartialSuccess_WhenWeeklySectionNeverAppears(Tool tool, string partial, bool clearsScreen)
    {
        using var tempDirectory = new TempDirectory();
        var session = new SequenceCliSession(partial, clearsScreen ? "Loading" : partial);
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(tool, tempDirectory.Path, (_, _) => session, timeProvider);

        var result = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(result.IsSuccess);
        var snapshot = Assert.Single(result.Snapshots!);
        Assert.Equal(UsageWindow.FiveHour, snapshot.Window);
        Assert.Equal(10, timeProvider.DelayCount);
    }

    [Fact]
    public async Task BypassThrottle_RepeatedWithin30Seconds_IsConsumedButThrottleStillApplies()
    {
        using var tempDirectory = new TempDirectory();
        var callCount = 0;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) =>
        {
            callCount++;
            return new FakeCliSession(CodexNormalStartup, ReadCodexFixture());
        }, timeProvider);

        await provider.GetUsageAsync(CancellationToken.None);
        timeProvider.Now += TimeSpan.FromMinutes(1);
        provider.BypassThrottleOnce();
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(2, callCount);

        timeProvider.Now += TimeSpan.FromSeconds(10);
        provider.BypassThrottleOnce();
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(2, callCount);

        timeProvider.Now += TimeSpan.FromSeconds(5);
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(2, callCount);

        timeProvider.Now += TimeSpan.FromSeconds(30);
        provider.BypassThrottleOnce();
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(3, callCount);
    }

    [Fact]
    public async Task GetUsageAsync_UsesShortenedRetryBudget_WhenPreviousSuccessWasTheSameSingleWindow()
    {
        using var tempDirectory = new TempDirectory();
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => new SequenceCliSession("Current session\n50% used\nResets 1am (Asia/Seoul)"), timeProvider);

        var first = await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(10, timeProvider.DelayCount);

        provider.BypassThrottleOnce();
        var second = await provider.GetUsageAsync(CancellationToken.None);

        Assert.True(first.IsSuccess);
        Assert.True(second.IsSuccess);
        Assert.NotSame(first, second);
        Assert.Equal(UsageWindow.FiveHour, Assert.Single(second.Snapshots!).Window);
        Assert.Equal(13, timeProvider.DelayCount);
    }

    [Fact]
    public async Task GetUsageAsync_CompleteParse_ClearsSingleWindowMemory_SoNextPartialRetriesFully()
    {
        using var tempDirectory = new TempDirectory();
        var timeProvider = new AutoAdvanceTimeProvider(DateTimeOffset.UtcNow);
        var partial = "Current session\n50% used\nResets 1am (Asia/Seoul)";
        var screens = new[] { partial, ReadClaudeFixture(), partial };
        var run = 0;
        var provider = new CliScrapeProvider(Tool.Claude, tempDirectory.Path, (_, _) => new SequenceCliSession(screens[run++]), timeProvider);

        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(10, timeProvider.DelayCount);

        timeProvider.Advance(TimeSpan.FromMinutes(11));
        var complete = await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(2, complete.Snapshots!.Count);
        Assert.Equal(10, timeProvider.DelayCount);

        timeProvider.Advance(TimeSpan.FromMinutes(11));
        await provider.GetUsageAsync(CancellationToken.None);
        Assert.Equal(20, timeProvider.DelayCount);
    }

    [Fact]
    public async Task BypassThrottle_OverlappingManualRefreshes_FirstCancelDoesNotClearSecondRequest()
    {
        using var tempDirectory = new TempDirectory();
        var callCount = 0;
        var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var provider = new CliScrapeProvider(Tool.Codex, tempDirectory.Path, (_, _) =>
        {
            callCount++;
            return new FakeCliSession(CodexNormalStartup, ReadCodexFixture());
        }, timeProvider);

        await provider.GetUsageAsync(CancellationToken.None);
        var firstToken = provider.BypassThrottleOnce();
        await provider.GetUsageAsync(CancellationToken.None);
        var secondToken = provider.BypassThrottleOnce();
        provider.CancelBypassThrottle(firstToken);
        timeProvider.Now += TimeSpan.FromSeconds(31);
        await provider.GetUsageAsync(CancellationToken.None);
        provider.CancelBypassThrottle(secondToken);
        await provider.GetUsageAsync(CancellationToken.None);

        Assert.Equal(3, callCount);
    }

    private sealed class SequenceCliSession : ICliSession
    {
        private readonly string[] _screens;
        private int _renderCalls;

        public SequenceCliSession(params string[] screens)
        {
            _screens = screens;
        }

        public bool Disposed { get; private set; }

        public Action<int>? OnRender { get; set; }

        private string? _typed;

        public List<string> Writes { get; } = new();

        public Task WriteAsync(string text, CancellationToken cancellationToken)
        {
            Writes.Add(text);
            _typed = text == "\r" ? null : text;
            return Task.CompletedTask;
        }

        public Task WaitForIdleAsync(TimeSpan quietPeriod, TimeSpan hardTimeout, CancellationToken cancellationToken) => Task.CompletedTask;

        public string RenderScreen()
        {
            if (_typed is not null)
            {
                return $"claude startup\n> {_typed}";
            }

            var call = _renderCalls++;
            OnRender?.Invoke(call);
            return call == 0 ? "claude startup" : _screens[Math.Min(call - 1, _screens.Length - 1)];
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class AutoAdvanceTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public AutoAdvanceTimeProvider(DateTimeOffset now)
        {
            _now = now;
        }

        public int DelayCount { get; private set; }

        public void Advance(TimeSpan amount) => _now += amount;

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new ImmediateTimer(this, callback, state, dueTime);

        private sealed class ImmediateTimer : ITimer
        {
            private readonly AutoAdvanceTimeProvider _owner;
            private readonly TimerCallback _callback;
            private readonly object? _state;

            public ImmediateTimer(AutoAdvanceTimeProvider owner, TimerCallback callback, object? state, TimeSpan dueTime)
            {
                _owner = owner;
                _callback = callback;
                _state = state;
                Change(dueTime, Timeout.InfiniteTimeSpan);
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    _owner.DelayCount++;
                    _owner._now += dueTime;
                    ThreadPool.QueueUserWorkItem(_ => _callback(_state));
                }

                return true;
            }

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}

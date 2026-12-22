using System.Text;
using System.Text.RegularExpressions;
using TokenMonitor.Core;

namespace TokenMonitor.Providers.Cli;

public delegate ICliSession CliSessionFactory(string executable, string workingDirectory);

public sealed class CliScrapeProvider : IUsageProvider
{
    private static readonly TimeSpan MinimumInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan RetryAfterFailureInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan HardTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(750);
    private static readonly TimeSpan ParseRetryInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ParseRetryWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan KnownPartialRetryWindow = TimeSpan.FromMilliseconds(1500);
    private const int HintMaxLength = 80;

    private static readonly Regex HintPattern = new(
        @"error|failed|failure|unable|couldn't|could not|rate.?limit|loading|timed out|try again",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex DialogPattern = new(
        @"^\s*[❯›>]?\s*\d+\.\s|\(y/n\)|Enter to confirm",
        RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.CultureInvariant);

    private static readonly Regex BorderOnlyPattern = new(@"^[\s─━│┃|╭╮╰╯┌┐└┘╌╍┄┅]*$", RegexOptions.CultureInvariant);

    private static readonly Regex FooterHintPattern = new(
        @"for shortcuts|esc to|enter to|ctrl\+|tab to|shift\+tab|context left|⏎|auto-accept|bypass permissions|plan mode|accept edits",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex StatusLinePattern = new(
        @"^(?![\s│┃|]*[>›❯»]).* · .*(?:~[\\/]|[A-Za-z]:\\)",
        RegexOptions.CultureInvariant);

    private static readonly Regex SuggestionRowPattern = new(@"^[\s│┃|]*[>›❯»]?\s*/\S+\s{2,}[^\s│┃|]", RegexOptions.CultureInvariant);

    private static readonly Regex RulePattern = new(@"^\s*─{10,}\s*$", RegexOptions.CultureInvariant);

    private static readonly string[] ProjectConfigEntries =
    [
        "CLAUDE.md", "CLAUDE.local.md", "AGENTS.md", "AGENTS.override.md", ".claude", ".codex", ".agents", ".mcp.json",
    ];

    private static readonly string[] ParentConfigFiles = ["CLAUDE.md", "CLAUDE.local.md", "AGENTS.md", "AGENTS.override.md"];

    private const string RedactedMarker = "[redacted]";
    private const int HintWordMaxLength = 15;
    private static readonly TimeSpan BypassMinimumSpacing = TimeSpan.FromSeconds(30);

    private static readonly Regex HintSeparatorPattern = new(@"[\s​-‍⁠﻿]+", RegexOptions.CultureInvariant);

    private static readonly char[] HintPunctuation = ['.', ',', ':', ';', '!', '?', '\'', '"', '(', ')', '…', '-'];

    private readonly Tool _tool;
    private readonly string _workingDirectory;
    private readonly CliSessionFactory _sessionFactory;
    private readonly TimeProvider _timeProvider;
    private readonly SemaphoreSlim _lock = new(1, 1);

    private DateTimeOffset? _lastRunAt;
    private UsageResult? _lastResult;
    private readonly object _bypassGate = new();
    private readonly HashSet<long> _pendingBypassTokens = new();
    private long _lastBypassToken;
    private DateTimeOffset? _lastBypassHonoredAt;
    private UsageWindow? _lastSingleWindow;

    public CliScrapeProvider(Tool tool, string workingDirectory, CliSessionFactory sessionFactory, TimeProvider timeProvider)
    {
        _tool = tool;
        _workingDirectory = workingDirectory;
        _sessionFactory = sessionFactory;
        _timeProvider = timeProvider;
    }

    public CliScrapeProvider(Tool tool)
        : this(tool, ResolveDefaultWorkingDirectory(), CreateDefaultSession, TimeProvider.System)
    {
    }

    public Tool Tool => _tool;

    public long BypassThrottleOnce()
    {
        lock (_bypassGate)
        {
            var token = ++_lastBypassToken;
            _pendingBypassTokens.Add(token);
            return token;
        }
    }

    public void CancelBypassThrottle(long token)
    {
        lock (_bypassGate)
        {
            _pendingBypassTokens.Remove(token);
        }
    }

    private bool ConsumeBypass()
    {
        lock (_bypassGate)
        {
            if (_pendingBypassTokens.Count == 0)
            {
                return false;
            }

            _pendingBypassTokens.Clear();
            return true;
        }
    }

    public async Task<UsageResult> GetUsageAsync(CancellationToken cancellationToken)
    {
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = _timeProvider.GetUtcNow();
            var bypass = ConsumeBypass();
            if (_lastRunAt is { } lastRunAt && _lastResult is { } lastResult)
            {
                // Self-imposed throttle, mirrors how the real APIs would rate-limit repeated requests.
                // A failed attempt gets a shorter cooldown so transient issues (e.g. expired token, update prompt) can recover sooner.
                var throttleInterval = lastResult.IsSuccess ? MinimumInterval : RetryAfterFailureInterval;
                if (now - lastRunAt < throttleInterval)
                {
                    if (!bypass || (_lastBypassHonoredAt is { } honoredAt && now - honoredAt < BypassMinimumSpacing))
                    {
                        return lastResult;
                    }

                    _lastBypassHonoredAt = now;
                }
            }

            UsageResult result;
            try
            {
                result = await RunAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                result = UsageResult.Failure(UsageFailureKind.Unavailable, "CLI 폴백이 20초 안에 응답하지 않았습니다");
            }

            _lastRunAt = _timeProvider.GetUtcNow();
            _lastResult = result;
            if (result.IsSuccess)
            {
                _lastSingleWindow = result.Snapshots!.Count == 1 ? result.Snapshots[0].Window : null;
            }

            return result;
        }
        finally
        {
            _lock.Release();
        }
    }

    private string DescribePromptIssue(string promptIssue, string executable) => promptIssue switch
    {
        "update prompt" => $"{executable} 업데이트 필요 — 터미널에서 {executable}를 실행해 업데이트하세요",
        "login prompt" => $"{executable} 로그인 필요 — 터미널에서 {executable}를 실행해 로그인하세요",
        "trust prompt" => $"{executable} 폴더 신뢰 필요 — {_workingDirectory}에서 {executable}를 실행해 승인하세요",
        "dialog" => $"{executable} 확인 대화상자가 표시되어 있어 Enter를 보내지 않았습니다 — 터미널에서 {executable}를 실행해 처리하세요",
        _ => $"CLI 폴백 설정 필요: {promptIssue}",
    };

    private async Task<UsageResult> RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            Directory.CreateDirectory(_workingDirectory);
        }
        catch (IOException ex)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, $"작업 디렉터리를 만들 수 없습니다: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, $"작업 디렉터리를 만들 수 없습니다: {ex.Message}");
        }

        var configEntry = FindProjectConfigEntry(_workingDirectory);
        if (configEntry is not null)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, $"프로젝트/에이전트 설정이 감지되어 CLI 폴백을 실행하지 않습니다: {configEntry} — 저장소나 에이전트 설정 폴더 밖의 작업 디렉터리를 사용하세요");
        }

        var (executable, usageCommand) = _tool == Tool.Claude ? ("claude", "/usage") : ("codex", "/status");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(HardTimeout);

        ICliSession session;
        try
        {
            session = _sessionFactory(executable, _workingDirectory);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, $"{executable} 실행에 실패했습니다: {ex.Message}");
        }

        try
        {
            await session.WaitForIdleAsync(QuietPeriod, HardTimeout, timeoutCts.Token).ConfigureAwait(false);

            var startupScreen = session.RenderScreen();
            var promptIssue = CliPromptDetector.Detect(startupScreen);
            if (promptIssue is not null)
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, DescribePromptIssue(promptIssue, executable));
            }

            await session.WriteAsync(usageCommand, timeoutCts.Token).ConfigureAwait(false);
            await session.WaitForIdleAsync(QuietPeriod, HardTimeout, timeoutCts.Token).ConfigureAwait(false);

            var typedScreen = session.RenderScreen();
            var typedPromptIssue = CliPromptDetector.Detect(typedScreen);
            if (typedPromptIssue is not null)
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, DescribePromptIssue(typedPromptIssue, executable));
            }

            if (DialogPattern.IsMatch(typedScreen))
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, DescribePromptIssue("dialog", executable));
            }

            if (!ShowsTypedCommand(typedScreen, usageCommand))
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, $"{executable} 입력 줄에서 {usageCommand} 입력을 확인하지 못해 Enter를 보내지 않았습니다");
            }

            if (session.RenderScreen() != typedScreen)
            {
                return UsageResult.Failure(UsageFailureKind.Unavailable, $"{executable} 화면이 바뀌어 Enter를 보내지 않았습니다");
            }

            await session.WriteAsync("\r", timeoutCts.Token).ConfigureAwait(false);
            await session.WaitForIdleAsync(QuietPeriod, HardTimeout, timeoutCts.Token).ConfigureAwait(false);

            var screen = session.RenderScreen();
            if (await AbortOnDialogAsync(session, screen, executable, timeoutCts.Token).ConfigureAwait(false) is { } dialogFailure)
            {
                return dialogFailure;
            }

            var result = ParseScreen(screen);
            if (IsComplete(result))
            {
                return result;
            }

            var best = result.IsSuccess ? result : null;
            var retryStart = _timeProvider.GetUtcNow();
            var retryDeadline = retryStart + (IsKnownPartial(result) ? KnownPartialRetryWindow : ParseRetryWindow);
            try
            {
                while (!IsComplete(result) && _timeProvider.GetUtcNow() < retryDeadline)
                {
                    await Task.Delay(ParseRetryInterval, _timeProvider, timeoutCts.Token).ConfigureAwait(false);
                    screen = session.RenderScreen();
                    if (await AbortOnDialogAsync(session, screen, executable, timeoutCts.Token).ConfigureAwait(false) is { } retryDialogFailure)
                    {
                        return retryDialogFailure;
                    }

                    result = ParseScreen(screen);
                    if (result.IsSuccess && (best is null || result.Snapshots!.Count >= best.Snapshots!.Count))
                    {
                        best = result;
                    }

                    if (IsKnownPartial(result) && retryStart + KnownPartialRetryWindow < retryDeadline)
                    {
                        retryDeadline = retryStart + KnownPartialRetryWindow;
                    }
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
            }

            if (IsComplete(result))
            {
                return result;
            }

            return best ?? AppendScreenHint(result, screen);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, $"CLI 세션과 통신 중 오류가 발생했습니다: {ex.Message}");
        }
        finally
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task<UsageResult?> AbortOnDialogAsync(ICliSession session, string screen, string executable, CancellationToken cancellationToken)
    {
        var issue = CliPromptDetector.Detect(screen);
        if (issue is null || issue == "update prompt")
        {
            return null;
        }

        try
        {
            await session.WriteAsync("\u001b", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }

        return UsageResult.Failure(UsageFailureKind.Unavailable, DescribePromptIssue(issue, executable));
    }

    private static bool ShowsTypedCommand(string screen, string command)
    {
        const string promptPattern = @"^[\s│┃|]*[>›❯»]\s*";
        var pattern = promptPattern + Regex.Escape(command) + @"[\s│┃|]*$";
        var lines = screen.Split('\n');
        for (var i = lines.Length - 1; i >= 2; i--)
        {
            if (RulePattern.IsMatch(lines[i].TrimEnd('\r')) &&
                RulePattern.IsMatch(lines[i - 2].TrimEnd('\r')) &&
                !string.IsNullOrWhiteSpace(lines[i - 1]) &&
                !RulePattern.IsMatch(lines[i - 1].TrimEnd('\r')))
            {
                for (var j = i + 1; j < lines.Length; j++)
                {
                    var line = lines[j].TrimEnd('\r');
                    if (Regex.IsMatch(line, promptPattern, RegexOptions.CultureInvariant) &&
                        !(char.IsWhiteSpace(line[0]) && SuggestionRowPattern.IsMatch(line)))
                    {
                        return false;
                    }
                }

                return Regex.IsMatch(lines[i - 1].TrimEnd('\r'), pattern, RegexOptions.CultureInvariant);
            }
        }

        for (var i = lines.Length - 1; i >= 0; i--)
        {
            var line = lines[i].TrimEnd('\r');
            if (!Regex.IsMatch(line, promptPattern, RegexOptions.CultureInvariant) && IsSkippableBelowComposer(line))
            {
                continue;
            }

            return Regex.IsMatch(line, pattern, RegexOptions.CultureInvariant);
        }

        return false;
    }

    private static bool IsSkippableBelowComposer(string line) =>
        string.IsNullOrWhiteSpace(line) ||
        BorderOnlyPattern.IsMatch(line) ||
        FooterHintPattern.IsMatch(line) ||
        SuggestionRowPattern.IsMatch(line) ||
        StatusLinePattern.IsMatch(line);

    private static bool IsComplete(UsageResult result) =>
        result.IsSuccess &&
        result.Snapshots!.Any(s => s.Window == UsageWindow.FiveHour) &&
        result.Snapshots!.Any(s => s.Window == UsageWindow.Weekly);

    private bool IsKnownPartial(UsageResult result) =>
        result.IsSuccess &&
        result.Snapshots!.Count == 1 &&
        _lastSingleWindow == result.Snapshots[0].Window;

    private UsageResult ParseScreen(string screen)
    {
        var observedAt = _timeProvider.GetUtcNow();
        return _tool == Tool.Claude
            ? ClaudeUsageScreenParser.Parse(screen, observedAt)
            : CodexStatusScreenParser.Parse(screen, observedAt);
    }

    private static UsageResult AppendScreenHint(UsageResult failure, string screen)
    {
        foreach (var rawLine in screen.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || !HintPattern.IsMatch(line) || line.Contains('@') || line.Contains("account", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            line = SanitizeHint(line);

            if (line.Length > HintMaxLength)
            {
                line = line[..HintMaxLength] + "…";
            }

            return UsageResult.Failure(failure.FailureKind!.Value, $"{failure.Message} — 화면: \"{line}\"", failure.FallbackMessage);
        }

        return failure;
    }

    private static ICliSession CreateDefaultSession(string executable, string workingDirectory)
    {
        var cmdPath = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var environment = new Dictionary<string, string> { ["NoDefaultCurrentDirectoryInExePath"] = "1" };
        return ConPtyCliSession.Start($"\"{cmdPath}\" /d /c {executable}", workingDirectory, environment);
    }

    private static string? FindProjectConfigEntry(string workingDirectory)
    {
        foreach (var name in ProjectConfigEntries)
        {
            var path = Path.Combine(workingDirectory, name);
            if (File.Exists(path) || Directory.Exists(path))
            {
                return path;
            }
        }

        for (var directory = Path.GetDirectoryName(Path.GetFullPath(workingDirectory)); directory is not null; directory = Path.GetDirectoryName(directory))
        {
            foreach (var name in ParentConfigFiles)
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path))
                {
                    return path;
                }
            }

            var gitPath = Path.Combine(directory, ".git");
            if (File.Exists(gitPath) || Directory.Exists(gitPath))
            {
                return gitPath;
            }
        }

        return null;
    }

    private static string SanitizeHint(string line)
    {
        var builder = new StringBuilder();
        var previousRedacted = false;
        foreach (var word in HintSeparatorPattern.Split(line))
        {
            if (word.Length == 0)
            {
                continue;
            }

            var redacted = !IsSafeHintWord(word);
            if (redacted && previousRedacted)
            {
                continue;
            }

            if (builder.Length > 0)
            {
                builder.Append(' ');
            }

            builder.Append(redacted ? RedactedMarker : word);
            previousRedacted = redacted;
        }

        return builder.ToString();
    }

    private static bool IsSafeHintWord(string word)
    {
        if (word.Length > HintWordMaxLength)
        {
            return false;
        }

        var core = word.Trim(HintPunctuation);
        if (core.Length == 0)
        {
            return true;
        }

        if (core.Length <= 4 && core.All(char.IsAsciiDigit))
        {
            return true;
        }

        return core.Split('\'').All(IsPlainWord);
    }

    private static bool IsPlainWord(string part)
    {
        if (part.Length == 0 || !part.All(char.IsLetter))
        {
            return false;
        }

        return part.All(char.IsLower) || part.All(char.IsUpper) || (char.IsUpper(part[0]) && part.Skip(1).All(char.IsLower));
    }

    public static string ResolveDefaultWorkingDirectory()
    {
        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA")
            ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "TokenMonitor", "cli-workdir");
    }
}

using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using TokenMonitor.Core;

namespace TokenMonitor.Providers.Antigravity;

public sealed record AntigravityCommandResult(int ExitCode, string StandardOutput, string StandardError, bool OutputTruncated = false);

public delegate Task<AntigravityCommandResult> AntigravityCommandRunner(CancellationToken cancellationToken);

public sealed class AntigravityCliProvider : IUsageProvider
{
    private static readonly TimeSpan HardTimeout = TimeSpan.FromSeconds(20);
    private static readonly Regex RateLimitPattern = new(
        @"rate[-_ ]?limit|too many requests|\b429\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly AntigravityCommandRunner _runner;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _timeout;

    public AntigravityCliProvider(AntigravityCommandRunner runner, TimeProvider timeProvider, TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(runner);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _runner = runner;
        _timeProvider = timeProvider;
        _timeout = timeout ?? HardTimeout;
    }

    public AntigravityCliProvider()
        : this(RunDefaultAsync, TimeProvider.System)
    {
    }

    public Tool Tool => Tool.Antigravity;

    public async Task<UsageResult> GetUsageAsync(CancellationToken cancellationToken)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_timeout);

        AntigravityCommandResult result;
        try
        {
            result = await _runner(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, $"agy usage가 {(int)Math.Ceiling(_timeout.TotalSeconds)}초 안에 응답하지 않았습니다");
        }
        catch (FileNotFoundException)
        {
            return UsageResult.Failure(UsageFailureKind.NotFound, "agy CLI를 찾을 수 없습니다");
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 2)
        {
            return UsageResult.Failure(UsageFailureKind.NotFound, "agy CLI를 찾을 수 없습니다");
        }
        catch (Exception ex) when (ex is IOException or Win32Exception or InvalidOperationException)
        {
            return UsageResult.Failure(UsageFailureKind.Unavailable, "agy CLI 실행에 실패했습니다");
        }

        if (result.OutputTruncated)
        {
            return UsageResult.Failure(UsageFailureKind.InvalidData, "agy 출력이 너무 큽니다");
        }

        var observedAt = _timeProvider.GetUtcNow();

        if (result.ExitCode != 0)
        {
            var stdoutIsJson = IsJsonObject(result.StandardOutput);
            if (stdoutIsJson)
            {
                var parsed = AntigravityUsageParser.Parse(result.StandardOutput, observedAt);
                if (parsed.IsSuccess || parsed.FailureKind == UsageFailureKind.Unauthorized)
                {
                    return parsed;
                }
            }

            if ((!stdoutIsJson && AntigravityUsageParser.ContainsAuthKeyword(result.StandardOutput))
                || AntigravityUsageParser.ContainsAuthKeyword(result.StandardError))
            {
                return UsageResult.Failure(UsageFailureKind.Unauthorized, "Antigravity 로그인이 필요합니다");
            }

            if ((!stdoutIsJson && ContainsRateLimitKeyword(result.StandardOutput))
                || ContainsRateLimitKeyword(result.StandardError))
            {
                return UsageResult.Failure(UsageFailureKind.RateLimited, "요청 제한");
            }

            return UsageResult.Failure(UsageFailureKind.Unavailable, $"agy usage 종료 코드 {result.ExitCode}");
        }

        return AntigravityUsageParser.Parse(result.StandardOutput, observedAt);
    }

    internal static string? ResolveExecutablePath()
    {
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            var defaultPath = Path.Combine(localAppData, "agy", "bin", "agy.exe");
            if (File.Exists(defaultPath))
            {
                return defaultPath;
            }
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
        {
            return null;
        }

        foreach (var rawEntry in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var entry = rawEntry.Trim('"');
            if (string.IsNullOrEmpty(entry) || !Path.IsPathRooted(entry))
            {
                continue;
            }

            var exeCandidate = Path.Combine(entry, "agy.exe");
            if (File.Exists(exeCandidate))
            {
                return exeCandidate;
            }

            var cmdCandidate = Path.Combine(entry, "agy.cmd");
            if (File.Exists(cmdCandidate))
            {
                return cmdCandidate;
            }
        }

        return null;
    }

    private static async Task<AntigravityCommandResult> RunDefaultAsync(CancellationToken cancellationToken)
    {
        var exePath = ResolveExecutablePath() ?? throw new FileNotFoundException("agy CLI executable not found.");
        var isBatch = exePath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || exePath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var startInfo = new ProcessStartInfo
        {
            FileName = isBatch ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetTempPath(),
        };
        startInfo.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        startInfo.Environment["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true";

        if (isBatch)
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/c");
            startInfo.ArgumentList.Add(exePath);
        }

        startInfo.ArgumentList.Add("usage");
        startInfo.ArgumentList.Add("--json");

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException("Failed to start agy process.");
        }

        try
        {
            process.StandardInput.Close();

            var output = await ReadBoundedOutputAsync(process.StandardOutput, process.StandardError, cancellationToken).ConfigureAwait(false);
            if (output is null)
            {
                return new AntigravityCommandResult(-1, string.Empty, string.Empty, OutputTruncated: true);
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return new AntigravityCommandResult(process.ExitCode, output.Value.Stdout, output.Value.Stderr, OutputTruncated: false);
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }
        }
    }

    internal static async Task<(string Stdout, string Stderr)?> ReadBoundedOutputAsync(TextReader stdout, TextReader stderr, CancellationToken cancellationToken)
    {
        var stdoutTask = BoundedText.ReadToEndAsync(stdout, BoundedText.MaxChars, cancellationToken);
        var stderrTask = BoundedText.ReadToEndAsync(stderr, BoundedText.MaxChars, cancellationToken);

        var firstDone = await Task.WhenAny(stdoutTask, stderrTask).ConfigureAwait(false);
        if (await firstDone.ConfigureAwait(false) is null)
        {
            return null;
        }

        var secondDone = firstDone == stdoutTask ? stderrTask : stdoutTask;
        if (await secondDone.ConfigureAwait(false) is null)
        {
            return null;
        }

        return (stdoutTask.Result!, stderrTask.Result!);
    }

    private static bool ContainsRateLimitKeyword(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        return RateLimitPattern.IsMatch(text);
    }

    private static bool IsJsonObject(string text)
    {
        var trimmed = text.AsSpan().TrimStart();
        if (trimmed.IsEmpty || trimmed[0] != '{')
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.ValueKind == JsonValueKind.Object;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return false;
        }
    }
}

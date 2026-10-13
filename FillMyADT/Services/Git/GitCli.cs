using Serilog;
using System.Diagnostics;

namespace FillMyADT.Services.Git;

/// <summary>
/// Runs git commands (git must be on PATH)
/// </summary>
internal static class GitCli
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(GitCli));

    private const int TimeoutSeconds = 5;
    public const string DateFormat = "yyyy-MM-dd HH:mm:ss";

    /// <summary>
    /// <c>--since/--until</c> arguments for a date range
    /// </summary>
    public static string DateRange(DateTime startDate, DateTime endDate) =>
        $"--since=\"{startDate.ToString(DateFormat)}\" --until=\"{endDate.ToString(DateFormat)}\"";

    /// <summary>
    /// Run a git command and return its output. Failures and timeouts are logged and return an empty string;
    /// cancellation by the caller throws.
    /// </summary>
    public static async Task<string> RunAsync(string workingDirectory, string arguments, CancellationToken cancellationToken)
    {
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "git",
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        });
        if (process == null)
            return string.Empty;

        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(TimeoutSeconds));
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        try
        {
            var errorTask = process.StandardError.ReadToEndAsync(linkedCts.Token);
            var output = await process.StandardOutput.ReadToEndAsync(linkedCts.Token);
            var error = await errorTask;
            await process.WaitForExitAsync(linkedCts.Token);

            if (process.ExitCode == 0)
                return output;

            Log.Warning("Git command failed in {Repository} with exit code {ExitCode}: git {Arguments}. {Error}",
                workingDirectory, process.ExitCode, arguments, error.Trim());
            return string.Empty;
        }
        catch (OperationCanceledException)
        {
            // Don't leave git running in the background, whether timed out or cancelled by the caller
            try { process.Kill(entireProcessTree: true); } catch { }

            if (cancellationToken.IsCancellationRequested)
                throw;

            Log.Warning("Git command timed out after {Seconds}s: git {Arguments}", TimeoutSeconds, arguments);
            return string.Empty;
        }
    }
}

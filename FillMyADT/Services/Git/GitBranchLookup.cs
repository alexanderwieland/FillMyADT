using FillMyADT.Helper;
using Serilog;
using System.IO;

namespace FillMyADT.Services.Git;

/// <summary>
/// Looks up which branch (and ticket) was checked out in the default repository on a past day.
/// Used for work gaps of days without Git checkouts.
/// </summary>
public class GitBranchLookup(string? defaultRepositoryPath)
{
    private static readonly ILogger Log = Serilog.Log.ForContext<GitBranchLookup>();

    private const int MaxEntries = 500;

    private string RepoName => Path.GetFileName(defaultRepositoryPath) ?? string.Empty;

    /// <summary>
    /// The branch currently checked out in the default repository
    /// </summary>
    public async Task<string?> GetCurrentBranchAsync(CancellationToken cancellationToken = default)
    {
        if (defaultRepositoryPath == null)
            return null;

        try
        {
            var output = await GitCli.RunAsync(defaultRepositoryPath, "rev-parse --abbrev-ref HEAD", cancellationToken);
            return string.IsNullOrWhiteSpace(output) ? null : output.Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Error getting current branch");
            return null;
        }
    }

    /// <summary>
    /// The branch checked out at <paramref name="time"/>, falling back to the current branch.
    /// Searches the reflog around that day first so past days are found regardless of how many operations happened since.
    /// </summary>
    public async Task<string?> GetBranchAtTimeAsync(DateTime time, CancellationToken cancellationToken = default)
    {
        if (defaultRepositoryPath == null)
        {
            Log.Warning("GetBranchAtTimeAsync: no default repository configured, cannot resolve branch for {Time}", time);
            return null;
        }

        try
        {
            var around = $"--after=\"{time.Date.AddDays(-1).ToString(GitCli.DateFormat)}\" --before=\"{time.AddHours(1).ToString(GitCli.DateFormat)}\" ";
            foreach (var window in new[] { around, string.Empty })
            {
                var output = await GitCli.RunAsync(defaultRepositoryPath, $"log -g {GitReflog.Format} {window}-n {MaxEntries}", cancellationToken);
                if (GitReflog.FindBranchAt(output, time) is { } branch)
                {
                    Log.Information("GetBranchAtTimeAsync: resolved branch '{Branch}' at {Time} in '{Repo}'", branch, time, RepoName);
                    return branch;
                }
            }

            Log.Warning("GetBranchAtTimeAsync: no checkout found in reflog of '{Repo}' for {Time}; falling back to current branch", RepoName, time);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "GetBranchAtTimeAsync: error querying reflog of '{Repo}' for {Time}", RepoName, time);
        }

        return await GetCurrentBranchAsync(cancellationToken);
    }

    /// <summary>
    /// The first ticket mentioned in any reflog entry (commit, rebase, checkout) of <paramref name="day"/>.
    /// Fallback when the checked-out branch name itself carries no ticket.
    /// </summary>
    public async Task<string?> GetTicketFromDayReflogAsync(DateTime day, CancellationToken cancellationToken = default)
    {
        if (defaultRepositoryPath == null)
            return null;

        try
        {
            var after = day.Date.AddDays(-1).ToString(GitCli.DateFormat);
            var before = day.Date.AddDays(1).ToString(GitCli.DateFormat);
            var output = await GitCli.RunAsync(defaultRepositoryPath,
                $"log -g {GitReflog.Format} --after=\"{after}\" --before=\"{before}\" -n {MaxEntries}", cancellationToken);

            foreach (var entry in GitReflog.Parse(output))
            {
                // Skip pure rebase noise lines (mid-step entries with no useful message)
                if (!entry.Action.Equals("rebase", StringComparison.OrdinalIgnoreCase) && TicketParser.FromText(entry.Action) is { } ticket)
                {
                    Log.Information("GetTicketFromDayReflogAsync: found ticket '{Ticket}' in reflog entry '{Action}' on {Date:d} in '{Repo}'",
                        ticket, entry.Action, day.Date, RepoName);
                    return ticket;
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "GetTicketFromDayReflogAsync: error scanning reflog of '{Repo}' for {Date:d}", RepoName, day.Date);
        }

        return null;
    }
}

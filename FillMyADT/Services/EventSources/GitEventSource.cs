using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using FillMyADT.Services.Git;
using Serilog;
using System.Diagnostics;
using System.IO;

namespace FillMyADT.Services.EventSources;

/// <summary>
/// Event source that reads Git repository history: commits and reflog entries (checkouts, rebases, commits).
/// Commits get the ticket from their message, else their refs, else the branch checked out at commit time.
/// </summary>
public class GitEventSource : IEventSource
{
    private static readonly ILogger Log = Serilog.Log.ForContext<GitEventSource>();

    private const int MaxCommitsPerRepo = 50;
    private const string DefaultCommitDescription = "Umsetzung";

    private readonly GitEventSourceConfig _config;
    private readonly List<string> _repositoryPaths;

    public const string SourceName = "Git History";

    public string Name => SourceName;

    public string Icon => "img/sources/git.svg";

    /// <summary>
    /// Branch lookups in the default repository, for days without checkouts
    /// </summary>
    public GitBranchLookup BranchLookup { get; }

    public GitEventSource(GitEventSourceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;

        (_repositoryPaths, var defaultRepositoryPath) = GitRepositories.Resolve(config);
        BranchLookup = new GitBranchLookup(defaultRepositoryPath);

        if (_repositoryPaths.Count == 0)
            Log.Warning("GitEventSource: initialized with NO repositories - source will not be available");
        else
            Log.Information("GitEventSource: initialized with {Count} repositories", _repositoryPaths.Count);
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.IsEnabled || _repositoryPaths.Count == 0)
        {
            if (_config.IsEnabled)
                Log.Warning("GitEventSource not available: no repositories configured or discovered");
            return false;
        }

        try
        {
            foreach (var repoPath in _repositoryPaths)
            {
                if (!string.IsNullOrWhiteSpace(await GitCli.RunAsync(repoPath, "rev-parse --git-dir", cancellationToken)))
                    return true;
            }
            Log.Warning("GitEventSource not available: none of the {Count} repositories are valid Git repos", _repositoryPaths.Count);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Git not available - error checking repositories");
        }

        return false;
    }

    public async Task<IEnumerable<Event>> GetEventsAsync(DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default)
    {
        if (!_config.IsEnabled)
            return [];

        var stopwatch = Stopwatch.StartNew();
        IReadOnlyList<string> reposToScan = _repositoryPaths;

        if (_config.FilterByRecentActivity)
        {
            var results = await Task.WhenAll(_repositoryPaths.Select(async repoPath =>
                (repoPath, hasActivity: await HasActivityAsync(repoPath, startDate, endDate, cancellationToken))));
            reposToScan = results.Where(r => r.hasActivity).Select(r => r.repoPath).ToList();
            Log.Information("GitEventSource: Scanning {ActiveCount} of {TotalCount} repositories with recent activity",
                reposToScan.Count, _repositoryPaths.Count);
        }

        // Scan repositories in parallel (bounded), merge results in original order
        using var throttle = new SemaphoreSlim(Environment.ProcessorCount);
        var perRepo = await Task.WhenAll(reposToScan.Select(async repoPath =>
        {
            await throttle.WaitAsync(cancellationToken);
            try
            {
                return await GetEventsFromRepositoryAsync(repoPath, startDate, endDate, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, "GitEventSource: error reading Git events from repository {RepoName} ({Path})", Path.GetFileName(repoPath), repoPath);
                return [];
            }
            finally
            {
                throttle.Release();
            }
        }));

        var allEvents = perRepo.SelectMany(e => e).ToList();
        Log.Information("GitEventSource: Found {EventCount} events from {RepoCount} repositories in {ElapsedMs}ms",
            allEvents.Count, reposToScan.Count, stopwatch.ElapsedMilliseconds);
        return allEvents.OrderBy(e => e.Timestamp);
    }

    /// <summary>
    /// Quick check whether a repository can have events in the range, to skip inactive ones
    /// </summary>
    private async Task<bool> HasActivityAsync(string repoPath, DateTime startDate, DateTime endDate, CancellationToken cancellationToken)
    {
        try
        {
            var gitDir = Path.Combine(repoPath, ".git");

            // Fast path: git files touched within the range
            if (_config.UseFetchHeadFilter && new[] { "FETCH_HEAD", "HEAD", "index" }
                    .Select(name => Path.Combine(gitDir, name))
                    .Any(file => File.Exists(file) && File.GetLastWriteTime(file) is var modified && modified >= startDate && modified <= endDate))
                return true;

            // If HEAD has not moved since before the range, it cannot contain commits from the range
            var headLog = Path.Combine(gitDir, "logs", "HEAD");
            if (File.Exists(headLog) && File.GetLastWriteTime(headLog) < startDate)
                return false;

            var range = GitCli.DateRange(startDate, endDate);
            if (!string.IsNullOrWhiteSpace(await GitCli.RunAsync(repoPath, $"log HEAD {range} --format=\"%H\" -n 1", cancellationToken)))
                return true;

            return _config.IncludeBranchSwitches
                && !string.IsNullOrWhiteSpace(await GitCli.RunAsync(repoPath, $"reflog {range} --format=%gd -n 1", cancellationToken));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "GitEventSource: error checking activity for repository {RepoName} ({Path})", Path.GetFileName(repoPath), repoPath);
            return false;
        }
    }

    private async Task<List<Event>> GetEventsFromRepositoryAsync(string repoPath, DateTime startDate, DateTime endDate, CancellationToken cancellationToken)
    {
        var tasks = new List<Task<List<Event>>>();
        if (_config.IncludeCommits) tasks.Add(GetCommitsAsync(repoPath, startDate, endDate, cancellationToken));
        if (_config.IncludeBranchSwitches) tasks.Add(GetReflogEventsAsync(repoPath, startDate, endDate, cancellationToken));

        var events = (await Task.WhenAll(tasks)).SelectMany(e => e).ToList();
        await ResolveCommitBranchesAsync(repoPath, events, cancellationToken);
        return events;
    }

    /// <summary>
    /// Commits without a ticket get the branch that was checked out (or rebased) at commit time
    /// </summary>
    private static async Task ResolveCommitBranchesAsync(string repoPath, List<Event> events, CancellationToken cancellationToken)
    {
        if (!events.Any(IsCommitWithoutTicket))
            return;

        // Query transitions once per repository, including checkouts before the requested day
        var history = await GitCli.RunAsync(repoPath,
            $"log -g {GitReflog.Format} --extended-regexp --grep-reflog=\"^checkout:|^rebase \\(finish\\):\"",
            cancellationToken);

        for (var i = 0; i < events.Count; i++)
        {
            if (IsCommitWithoutTicket(events[i]))
                events[i] = WithBranch(events[i], GitReflog.FindBranchAt(history, events[i].Timestamp));
        }
    }

    private static bool IsCommitWithoutTicket(Event evt) => evt.EventType == EventType.Commit && evt.Tickets.Count == 0;

    private async Task<List<Event>> GetCommitsAsync(string repoPath, DateTime startDate, DateTime endDate, CancellationToken cancellationToken)
    {
        var events = new List<Event>();
        var repoName = Path.GetFileName(repoPath);
        var branchesArg = _config.IncludeBranches.Count > 0 ? string.Join(" ", _config.IncludeBranches) : "HEAD";

        var output = await GitCli.RunAsync(repoPath,
            $"log {branchesArg} {GitCli.DateRange(startDate, endDate)} --format=\"%H|%aI|%an|%ae|%D|%s\" -n {MaxCommitsPerRepo}",
            cancellationToken);

        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            // Subject is last and split with a limit, so '|' inside commit messages is preserved
            var parts = line.TrimEnd('\r').Split('|', 6);
            if (parts.Length != 6 || !DateTime.TryParse(parts[1], out var timestamp)
                || !Matches(parts[2], _config.FilterByAuthorName) || !Matches(parts[3], _config.FilterByAuthorEmail))
                continue;

            // git filters by commit date, but a rebased/squashed commit keeps its original author date
            // (possibly weeks ago); such a commit is not an event of the requested range
            if (timestamp < startDate || timestamp > endDate)
                continue;

            var (refs, message) = (parts[4], parts[5]);
            var commit = CreateEvent(repoName, timestamp, EventType.Commit, CommitDescription(message),
                ticket: TicketParser.FromText(message) ?? TicketParser.FromText(refs));
            events.Add(WithBranch(commit, GitReflog.BranchFromRefs(refs)));
        }

        return events;
    }

    /// <summary>
    /// Checkouts, rebases (start/finish) and commits from the reflog of the date range
    /// </summary>
    private async Task<List<Event>> GetReflogEventsAsync(string repoPath, DateTime startDate, DateTime endDate, CancellationToken cancellationToken)
    {
        var events = new List<Event>();
        var repoName = Path.GetFileName(repoPath);
        var output = await GitCli.RunAsync(repoPath, $"reflog {GitCli.DateRange(startDate, endDate)} {GitReflog.Format}", cancellationToken);

        foreach (var entry in GitReflog.Parse(output))
        {
            if (entry.Timestamp < startDate)
                break; // reflog is newest-first
            if (entry.Timestamp > endDate)
                continue;

            var action = entry.Action;
            var reflogEvent =
                action.Contains("rebase", StringComparison.OrdinalIgnoreCase) ? await CreateRebaseEventAsync(entry, repoPath, repoName, cancellationToken)
                : action.Contains("checkout", StringComparison.OrdinalIgnoreCase) ? CreateCheckoutEvent(entry, repoName)
                : action.StartsWith("commit", StringComparison.OrdinalIgnoreCase) ? await CreateReflogCommitEventAsync(entry, repoPath, repoName, cancellationToken)
                : null;
            if (reflogEvent != null)
                events.Add(reflogEvent);
        }

        return events;
    }

    /// <summary>
    /// BranchSwitch event; the ticket comes from the destination branch only
    /// </summary>
    private Event CreateCheckoutEvent(GitReflog.Entry entry, string repoName) =>
        WithBranch(CreateEvent(repoName, entry.Timestamp, EventType.BranchSwitch, entry.Action), GitReflog.CheckoutTarget(entry.Action));

    /// <summary>
    /// Start: resolves the target commit to its subject and branch. Finish: the branch that was rebased.
    /// All other rebase steps (pick, squash, amend, ...) are skipped as noise.
    /// </summary>
    private async Task<Event?> CreateRebaseEventAsync(GitReflog.Entry entry, string repoPath, string repoName, CancellationToken cancellationToken)
    {
        if (GitReflog.RebaseStartHash(entry.Action) is { } targetHash)
        {
            var shortHash = targetHash[..Math.Min(7, targetHash.Length)];
            var logParts = (await GitCli.RunAsync(repoPath, $"log -1 --format=%s|%D {targetHash}", cancellationToken)).Trim().Split('|');
            var description = string.IsNullOrWhiteSpace(logParts[0])
                ? $"Rebase started onto {shortHash}"
                : $"Rebase onto {shortHash}: {logParts[0].Trim()}";

            var rebaseStart = CreateEvent(repoName, entry.Timestamp, EventType.BranchSwitch, description, isRebase: true);
            return WithBranch(rebaseStart, GitReflog.BranchFromRefs(logParts.Length > 1 ? logParts[1] : string.Empty));
        }

        if (GitReflog.RebaseFinishBranch(entry.Action) is { } branch)
            return WithBranch(CreateEvent(repoName, entry.Timestamp, EventType.BranchSwitch, $"Rebase finished: {branch}", isRebase: true), branch);

        return null;
    }

    /// <summary>
    /// Commit event from a "commit: message" or "commit (amend): message" entry.
    /// The ticket comes from the message, else from the commit's branch refs.
    /// </summary>
    private async Task<Event> CreateReflogCommitEventAsync(GitReflog.Entry entry, string repoPath, string repoName, CancellationToken cancellationToken)
    {
        var colonIndex = entry.Action.IndexOf(':');
        var message = colonIndex > 0 && colonIndex < entry.Action.Length - 1 ? entry.Action[(colonIndex + 1)..].Trim() : entry.Action;

        var commit = CreateEvent(repoName, entry.Timestamp, EventType.Commit, CommitDescription(message),
            ticket: TicketParser.FromText(message)) with { CommitHash = entry.Hash };
        return WithBranch(commit, GitReflog.BranchFromRefs(await GitCli.RunAsync(repoPath, $"log -1 --format=%D {entry.Hash}", cancellationToken)));
    }

    private Event CreateEvent(string repoName, DateTime timestamp, EventType eventType, string description,
        string? ticket = null, bool isRebase = false) => new()
    {
        Source = $"{Name} - {repoName}",
        Timestamp = timestamp,
        EventType = eventType,
        Description = description,
        Repository = repoName,
        Tickets = ticket is null ? [] : [ticket],
        IsRebase = isRebase
    };

    /// <summary>
    /// The event with the given branch and, unless it already has a ticket, the ticket parsed from the branch name
    /// </summary>
    private static Event WithBranch(Event evt, string? branch)
    {
        if (string.IsNullOrEmpty(branch))
            return evt;

        return evt.Tickets.Count > 0 || TicketParser.FromText(branch) is not { } ticket
            ? evt with { Branch = branch }
            : evt with { Branch = branch, Tickets = [ticket] };
    }

    private static string CommitDescription(string message) => message.Length < 7 ? DefaultCommitDescription : message;

    private static bool Matches(string value, string? filter) =>
        string.IsNullOrWhiteSpace(filter) || value.Contains(filter, StringComparison.OrdinalIgnoreCase);
}

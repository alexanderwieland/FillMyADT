using System.Diagnostics;
using System.Globalization;
using System.IO;
using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using FillMyADT.Services.EventSources;

namespace FillMyADT.Tests;

public class GitEventSourceTests : IDisposable
{
    private static readonly DateTime Day = new(2026, 10, 15);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"FillMyADT-GitTests-{Guid.NewGuid():N}");

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CommitsResolveTicketsFromTheirOwnHistoricalBranch(bool includeReflog, bool ticketInMessage)
    {
        var repository = CreateRepository("Therapy");
        var defaultRepository = CreateRepository("Default");
        RunGit(defaultRepository, Day.AddDays(-1), "checkout", "-b", "aw/#77777");
        RunGit(repository, Day.AddDays(-1).AddHours(17), "checkout", "-b", "aw/#42854");
        var prefix = ticketInMessage ? "#12345 " : string.Empty;
        RunGit(repository, Day.AddHours(8), "commit", "--allow-empty", "-m", prefix + "First implementation");
        RunGit(repository, Day.AddHours(9), "commit", "--allow-empty", "-m", prefix + "Second implementation");
        RunGit(repository, Day.AddHours(10), "commit", "--amend", "--allow-empty", "-m", prefix + "Revised implementation");
        RunGit(repository, Day.AddHours(11), "checkout", "-b", "aw/#99999");
        RunGit(repository, Day.AddHours(11), "commit", "--allow-empty", "-m", "Later unrelated work");

        var source = new GitEventSource(new GitEventSourceConfig
        {
            AutoDiscoverRepositories = false,
            RepositoryPaths = [repository],
            DefaultRepositoryPath = defaultRepository,
            FilterByRecentActivity = false,
            IncludeBranchSwitches = includeReflog
        });

        var events = (await source.GetEventsAsync(Day, Day.AddHours(10).AddMinutes(30), TestContext.Current.CancellationToken)).ToList();
        var commits = events.Where(e => e.EventType == EventType.Commit).ToList();
        Assert.Equal(includeReflog ? 5 : 2, commits.Count);
        Assert.All(commits, commit =>
        {
            Assert.Equal(ticketInMessage ? "12345" : "42854", commit.Ticket);
            Assert.Equal("Therapy", commit.Repository);
            Assert.DoesNotContain("'", commit.Description ?? string.Empty);
        });
        if (!ticketInMessage)
            Assert.All(commits, commit => Assert.Equal("aw/#42854", commit.Branch));
        if (includeReflog)
        {
            var amended = Assert.Single(commits, e => e.Timestamp == Day.AddHours(10));
            Assert.Equal(40, amended.CommitHash?.Length);
            Assert.Equal(prefix + "Revised implementation", amended.Description);
        }
    }

    [Fact]
    public async Task CheckoutEventsHaveUnquotedBranchAndDescription()
    {
        var repository = CreateRepository("Checkout");
        RunGit(repository, Day.AddHours(8), "checkout", "-b", "aw/#42854");
        var source = new GitEventSource(new GitEventSourceConfig
        {
            AutoDiscoverRepositories = false,
            RepositoryPaths = [repository],
            DefaultRepositoryPath = null,
            FilterByRecentActivity = false
        });

        var events = await source.GetEventsAsync(Day, Day.AddDays(1), TestContext.Current.CancellationToken);

        var checkout = Assert.Single(events);
        Assert.Equal(EventType.BranchSwitch, checkout.EventType);
        Assert.Equal("aw/#42854", checkout.Branch);
        Assert.Equal("42854", checkout.Ticket);
        Assert.Equal("checkout: moving from master to aw/#42854", checkout.Description);
    }

    [Theory]
    [InlineData(true, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(false, false, 25)]
    [InlineData(true, true, 25)]
    public async Task HistoricalCheckoutAndRebaseAreFoundDespiteOldCommitsAndLaterActivity(
        bool filterByRecentActivity, bool useFetchHeadFilter, int laterCommits)
    {
        var repository = CreateRepository("Rebase");
        RunGit(repository, Day.AddDays(-1).AddHours(7), "checkout", "-b", "aw/#42899");
        RunGit(repository, Day.AddDays(-1).AddHours(7), "commit", "--allow-empty", "-m", "#42899 Refactored and extended Templates");
        RunGit(repository, Day.AddDays(-1).AddHours(8), "checkout", "master");
        RunGit(repository, Day.AddDays(-1).AddHours(8), "commit", "--allow-empty", "-m", "Updated master implementation");
        var checkoutTime = Day.AddHours(8).AddMinutes(49).AddSeconds(49);
        RunGit(repository, checkoutTime, "checkout", "aw/#42899");
        var rebaseTime = Day.AddHours(8).AddMinutes(50).AddSeconds(2);
        RunGit(repository, rebaseTime, "rebase", "master");
        RunGit(repository, Day.AddHours(16).AddMinutes(50), "commit", "--allow-empty", "-m", "fixes and improivements");
        RunGit(repository, Day.AddDays(1).AddHours(8), "checkout", "master");
        for (var i = 0; i < laterCommits; i++)
            RunGit(repository, Day.AddDays(1).AddHours(9).AddMinutes(i), "commit", "--allow-empty", "-m", $"Later work {i}");

        var source = new GitEventSource(new GitEventSourceConfig
        {
            AutoDiscoverRepositories = false,
            RepositoryPaths = [repository],
            DefaultRepositoryPath = repository,
            FilterByRecentActivity = filterByRecentActivity,
            UseFetchHeadFilter = useFetchHeadFilter,
            IncludeCommits = false
        });

        var events = (await source.GetEventsAsync(Day, Day.AddDays(1), TestContext.Current.CancellationToken)).ToList();

        Assert.All(events, e => Assert.Equal(Day, e.Timestamp.Date));
        var commit = Assert.Single(events, e => e.EventType == EventType.Commit);
        Assert.Equal("fixes and improivements", commit.Description);
        Assert.Equal("aw/#42899", commit.Branch);
        Assert.Equal("42899", commit.Ticket);
        var checkout = Assert.Single(events, e => e.Timestamp == checkoutTime);
        Assert.Equal("checkout: moving from master to aw/#42899", checkout.Description);
        Assert.Equal("aw/#42899", checkout.Branch);
        Assert.Equal("42899", checkout.Ticket);
        var finish = Assert.Single(events, e => e.Description == "Rebase finished: aw/#42899");
        Assert.Equal(rebaseTime, finish.Timestamp);
        Assert.Equal("42899", finish.Ticket);
    }

    private string CreateRepository(string name)
    {
        var path = Path.Combine(_directory, name);
        Directory.CreateDirectory(path);
        RunGit(path, Day.AddDays(-2), "init", "--initial-branch=master");
        RunGit(path, Day.AddDays(-2), "config", "user.name", "Test Author");
        RunGit(path, Day.AddDays(-2), "config", "user.email", "test@example.invalid");
        RunGit(path, Day.AddDays(-2), "config", "commit.gpgsign", "false");
        RunGit(path, Day.AddDays(-2), "commit", "--allow-empty", "-m", "Initial commit");
        return path;
    }

    private static void RunGit(string path, DateTime time, params string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = path,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        var date = new DateTimeOffset(time).ToString("O", CultureInfo.InvariantCulture);
        info.Environment["GIT_AUTHOR_DATE"] = date;
        info.Environment["GIT_COMMITTER_DATE"] = date;
        info.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        info.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        if (!process.WaitForExit(10000))
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Test Git command timed out.");
        }
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)} failed: {error.GetAwaiter().GetResult()} {output.GetAwaiter().GetResult()}");
    }

    public void Dispose()
    {
        if (!Directory.Exists(_directory))
            return;
        foreach (var file in Directory.EnumerateFiles(_directory, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(_directory, recursive: true);
    }
}

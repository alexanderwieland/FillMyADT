using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Services.Git;
using Serilog;

namespace FillMyADT.Services.TimeSlots;

/// <summary>
/// Which branch (and ticket) was checked out when during the day. Built from the day's Git checkouts or,
/// if there are none, from the default repository's reflog, so work gaps get the ticket of that day's branch.
/// </summary>
internal sealed class BranchTimeline
{
    private static readonly ILogger Log = Serilog.Log.ForContext<BranchTimeline>();

    public readonly record struct Entry(DateTime Time, string Branch, string? Ticket);

    // Sorted by time
    private readonly List<Entry> _entries;

    private BranchTimeline(List<Entry> entries) => _entries = entries;

    public static BranchTimeline Empty { get; } = new([]);

    /// <summary>
    /// The branch checked out at or before <paramref name="time"/>, or null if none was yet
    /// </summary>
    public Entry? At(DateTime time)
    {
        var earlier = _entries.Where(e => e.Time <= time).ToList();
        return earlier.Count > 0 ? earlier.MaxBy(e => e.Time) : null;
    }

    /// <summary>
    /// Ticket of the branch checked out at <paramref name="time"/>; before the first checkout the first branch's ticket
    /// </summary>
    public string? TicketAt(DateTime time) => (At(time) ?? _entries.FirstOrDefault()).Ticket;

    public static async Task<BranchTimeline> BuildAsync(IReadOnlyList<Event> events, GitBranchLookup? git, CancellationToken cancellationToken)
    {
        try
        {
            var entries = FromCheckouts(events);
            if (entries.Count == 0 && git != null)
                entries = await FromDefaultRepositoryAsync(git, events.Min(e => e.Timestamp).Date, cancellationToken);
            return new BranchTimeline(entries);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Could not build branch history");
            return Empty;
        }
    }

    private static List<Entry> FromCheckouts(IReadOnlyList<Event> events)
    {
        var entries = new List<Entry>();
        var checkouts = events.Where(e => e.IsCheckout()).OrderBy(e => e.Timestamp).ToList();

        // The first checkout of the day tells which branch was checked out until then ("moving from X to Y")
        if (checkouts.Count > 0 && GitReflog.CheckoutSource(checkouts[0].Description) is { } branchBefore)
            entries.Add(new Entry(checkouts[0].Timestamp.Date, branchBefore, TicketParser.FromText(branchBefore)));

        foreach (var checkout in checkouts)
        {
            if (checkout.Branch is not { } branch)
                continue;

            var ticket = checkout.Ticket ?? TicketParser.FromText(branch) ?? checkout.CheckoutTicket(events);
            entries.Add(new Entry(checkout.Timestamp, branch, ticket));
            Log.Debug("Branch switch at {Time}: {Branch} (Ticket: {Ticket})", checkout.Timestamp, branch, ticket ?? "none");
        }
        return entries;
    }

    /// <summary>
    /// No checkouts that day: use the branch checked out at midday in the default repository (not the current one),
    /// and if its name carries no ticket, the first ticket mentioned in that day's reflog.
    /// </summary>
    private static async Task<List<Entry>> FromDefaultRepositoryAsync(GitBranchLookup git, DateTime day, CancellationToken cancellationToken)
    {
        Log.Information("BuildBranchHistory: no branch switches in events for {Date:d}, querying default repo reflog at midday", day);

        var dayBranch = await git.GetBranchAtTimeAsync(day.AddHours(12), cancellationToken);
        if (!string.IsNullOrEmpty(dayBranch))
        {
            var ticket = TicketParser.FromText(dayBranch)
                ?? await git.GetTicketFromDayReflogAsync(day, cancellationToken);
            Log.Information("BuildBranchHistory: default branch for {Date:d} is '{Branch}', ticket: {Ticket}", day, dayBranch, ticket ?? "(none)");
            return [new Entry(day, dayBranch, ticket)];
        }

        var currentBranch = await git.GetCurrentBranchAsync(cancellationToken);
        if (!string.IsNullOrEmpty(currentBranch))
        {
            var ticket = TicketParser.FromText(currentBranch);
            Log.Warning("BuildBranchHistory: could not resolve branch for {Date:d} via reflog; using current branch '{Branch}', ticket: {Ticket}",
                day, currentBranch, ticket ?? "(none)");
            return [new Entry(DateTime.MinValue, currentBranch, ticket)];
        }

        Log.Warning("BuildBranchHistory: no branch resolved at all for {Date:d} — filler slots will have no ticket", day);
        return [];
    }
}

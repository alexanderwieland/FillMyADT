using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Services.Git;

namespace FillMyADT.Services.TimeSlots;

/// <summary>
/// Git related interpretation of events
/// </summary>
internal static class GitEventExtensions
{
    // Branches that don't belong to a ticket; work on them has no ticket unless a commit says so
    private static readonly HashSet<string> DefaultBranches = new(StringComparer.OrdinalIgnoreCase) { "master", "main", "develop" };

    /// <summary>
    /// A branch switch that is a real checkout; rebase steps are also logged as branch switches but don't count
    /// </summary>
    public static bool IsCheckout(this Event evt) => evt.EventType == EventType.BranchSwitch && !evt.IsRebase;

    /// <summary>
    /// Ticket of the branch a checkout moved to (see <see cref="BranchSwitchTicket"/>). For a branch without ticket
    /// in its name (e.g. "claude/template-changekey"):
    /// 1. the ticket of the first commit made on it that day, else
    /// 2. the ticket of the branch it was first entered from that day (a side branch of that ticket's work).
    ///    Not for default branches like master.
    /// </summary>
    public static string? CheckoutTicket(this Event checkout, IEnumerable<Event> dayEvents)
    {
        if (checkout.BranchSwitchTicket() is { } ticket)
            return ticket;
        if (checkout.Branch is not { } branch)
            return null;

        var repositoryEvents = dayEvents.Where(e => e.Repository == checkout.Repository).OrderBy(e => e.Timestamp).ToList();
        var commitTicket = repositoryEvents
            .Where(e => e.EventType == EventType.Commit && e.Branch == branch)
            .Select(e => e.Ticket)
            .FirstOrDefault(t => t != null);
        if (commitTicket != null || DefaultBranches.Contains(branch))
            return commitTicket;

        var firstCheckout = repositoryEvents.FirstOrDefault(e => e.IsCheckout() && e.Branch == branch);
        return TicketParser.FromText(GitReflog.CheckoutSource(firstCheckout?.Description));
    }

    /// <summary>
    /// Ticket of the branch a checkout moved to. Checking out a bare commit hash (detached HEAD)
    /// falls back to the branch it moved away from.
    /// </summary>
    public static string? BranchSwitchTicket(this Event branchSwitch)
    {
        var branch = branchSwitch.Branch;
        var ticket = branchSwitch.Ticket ?? TicketParser.FromText(branch);
        var isDetachedHash = branch is { Length: >= 7 } && branch.All(Uri.IsHexDigit);

        return ticket ?? (isDetachedHash ? TicketParser.FromText(GitReflog.CheckoutSource(branchSwitch.Description)) : null);
    }
}

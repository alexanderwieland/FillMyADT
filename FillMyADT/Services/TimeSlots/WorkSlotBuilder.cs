using FillMyADT.Helper;
using FillMyADT.Models;

namespace FillMyADT.Services.TimeSlots;

/// <summary>
/// Fills a gap between fixed blocks with Git work slots. The gap is split where the ticket changes
/// (commit or checkout); each slot gets a ticket, a description and the repository/branch.
/// </summary>
internal sealed class WorkSlotBuilder(DateOnly date, List<Event> workEvents, BranchTimeline branches)
{
    private const int TicketChangeRoundingMinutes = 15;

    public List<TimeSlot> Fill(TimeOnly start, TimeOnly end)
    {
        var ticketChanges = GetTicketChanges(start, end);
        if (ticketChanges.Count == 0)
            return [CreateSlot(start, end, FindTicket(start, end))];

        // Ticket at the start of the gap: from the last checkout before it, else the branch checked out then
        // (e.g. the one the day's first checkout moved away from), else the first ticket of the changes inside the gap
        var slotStart = date.ToDateTime(start);
        var priorCheckout = workEvents
            .Where(e => e.IsCheckout() && e.Timestamp <= slotStart)
            .OrderByDescending(e => e.Timestamp)
            .FirstOrDefault();
        var currentTicket = priorCheckout is not null
            ? priorCheckout.CheckoutTicket(workEvents)
            : branches.At(slotStart)?.Ticket ?? ticketChanges.Select(change => change.Ticket).FirstOrDefault(ticket => ticket != null);

        // Split the gap into segments where the ticket changes
        var segments = new List<(TimeOnly Start, TimeOnly End, string? Ticket)>();
        var segmentStart = start;
        foreach (var (time, ticket) in ticketChanges)
        {
            if (ticket == currentTicket)
                continue;

            if (time > segmentStart && time < end)
            {
                segments.Add((segmentStart, time, currentTicket));
                segmentStart = time;
            }

            currentTicket = ticket;
        }
        segments.Add((segmentStart, end, currentTicket));

        var slots = new List<TimeSlot>();
        string? previousTicket = null;
        foreach (var segment in segments)
        {
            var ticket = segment.Ticket ?? FindTicketForUnticketedSegment(segment.Start, segment.End, previousTicket);
            slots.Add(CreateSlot(segment.Start, segment.End, ticket));
            previousTicket = ticket;
        }
        return slots;
    }

    /// <summary>
    /// A segment without ticket that contains a commit with ticket was work on that ticket (e.g. committed from
    /// another worktree while a ticketless branch was checked out here). Otherwise a short stint of at most a quarter
    /// hour after ticket work (e.g. switching to master to pull) still counts for that ticket.
    /// </summary>
    private string? FindTicketForUnticketedSegment(TimeOnly start, TimeOnly end, string? previousTicket) =>
        EventsBetween(start, end).Where(e => e.EventType == EventType.Commit).Select(e => e.Ticket).FirstOrDefault(t => t != null)
        ?? ((end - start).TotalMinutes <= TicketChangeRoundingMinutes ? previousTicket : null);

    /// <summary>
    /// Commits and checkouts inside the gap, with their time rounded to the quarter hour and their ticket.
    /// A checkout without ticket is a change too (to "no ticket").
    /// </summary>
    private List<(TimeOnly Time, string? Ticket)> GetTicketChanges(TimeOnly start, TimeOnly end) =>
        EventsBetween(start, end)
            .Where(e => e.EventType == EventType.Commit || e.IsCheckout())
            .OrderBy(e => e.Timestamp)
            .Select(e => (Time: TimeHelper.RoundNearest(TimeOnly.FromDateTime(e.Timestamp), TicketChangeRoundingMinutes),
                Ticket: e.IsCheckout() ? e.CheckoutTicket(workEvents) : e.Ticket,
                IsCheckout: e.IsCheckout()))
            .Where(change => change.Ticket is not null || change.IsCheckout)
            .Select(change => (change.Time, change.Ticket))
            .ToList();

    /// <summary>
    /// Ticket for a gap without ticket changes: events inside the gap, then later events of the day
    /// (branches/commits are often created after the work started), then the branch at gap start, then any event.
    /// </summary>
    private string? FindTicket(TimeOnly start, TimeOnly end) =>
        GetTicketFromEvents(EventsBetween(start, end))
        ?? workEvents.Where(e => TimeOnly.FromDateTime(e.Timestamp) >= end).OrderBy(e => e.Timestamp).Select(e => e.Ticket).FirstOrDefault(t => t != null)
        ?? branches.TicketAt(date.ToDateTime(start))
        ?? GetTicketFromEvents(workEvents);

    private TimeSlot CreateSlot(TimeOnly start, TimeOnly end, string? ticket)
    {
        var slotEvents = EventsBetween(start, end);

        // Without own events the description comes from other events of the same ticket
        var descriptionEvents = slotEvents.Count > 0
            ? slotEvents
            : workEvents.Where(e => e.Ticket == ticket).ToList();

        // Repository and branch of the first Git event in the slot, else the branch checked out at slot start
        var gitEvent = slotEvents.FirstOrDefault(e => e.EventType is EventType.Commit or EventType.BranchSwitch);

        return new TimeSlot
        {
            Date = date,
            StartTime = start,
            EndTime = end,
            Tickets = ticket is null ? [] : [ticket],
            Text = GetDescription(descriptionEvents),
            Category = TimeSlotCategory.Work,
            Repository = gitEvent?.Repository,
            Branch = gitEvent?.Branch ?? NonEmpty(branches.At(date.ToDateTime(start))?.Branch)
        };
    }

    private List<Event> EventsBetween(TimeOnly start, TimeOnly end) =>
        workEvents.Where(e => TimeOnly.FromDateTime(e.Timestamp) >= start && TimeOnly.FromDateTime(e.Timestamp) < end).ToList();

    /// <summary>
    /// Prefer commit tickets (more specific than branch-level tickets), then any event's ticket
    /// </summary>
    private static string? GetTicketFromEvents(List<Event> events) =>
        events.Where(e => e.EventType == EventType.Commit).Select(e => e.Ticket).FirstOrDefault(t => t != null)
        ?? events.Select(e => e.Ticket).FirstOrDefault(t => t != null);

    /// <summary>
    /// The most detailed commit message, else the first non-checkout event
    /// </summary>
    private static string GetDescription(List<Event> events)
    {
        var evt = events.Where(e => e.EventType == EventType.Commit).MaxBy(e => e.Description?.Length ?? 0)
            ?? events.FirstOrDefault(e => e.EventType != EventType.BranchSwitch);

        if (evt == null)
            return "Work";

        return string.IsNullOrWhiteSpace(evt.Description) ? evt.EventType.ToString() : evt.Description;
    }

    private static string? NonEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;
}

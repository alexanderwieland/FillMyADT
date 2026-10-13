using FillMyADT.Models;
using Serilog;

namespace FillMyADT.Services.TimeSlots;

/// <summary>
/// A block of the day with a fixed time: Outlook meeting, browser ticket block (Redmine/TFS) or the lunch break
/// </summary>
internal sealed record FixedBlock(TimeOnly Start, TimeOnly End, string Subject, TimeSlotCategory Category,
    IReadOnlyList<string> Tickets, IReadOnlyDictionary<string, string> Details)
{
    public bool IsBreak => Category == TimeSlotCategory.Break;

    /// <summary>
    /// Browser-derived ticket blocks are flexible and must yield to fixed Outlook meetings
    /// </summary>
    public bool IsFlexible => Category is TimeSlotCategory.RedmineTickets or TimeSlotCategory.TfsWork or TimeSlotCategory.TicketCreation;

    public bool IsFixedMeeting => !IsBreak && !IsFlexible;
}

/// <summary>
/// Collects the fixed blocks of a day within the working hours and makes them non-overlapping.
/// Work slots are filled into the gaps between them.
/// </summary>
internal static class FixedBlockPlanner
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(FixedBlockPlanner));

    public static List<FixedBlock> Plan(List<Event> dayEvents, List<Event> workEvents, TimeOnly workStart, TimeOnly workEnd)
    {
        var blocks = ExtractBlocks(dayEvents, workStart, workEnd);

        // No lunch break reported by Windows: detect one if the working hours cover the break window
        if (!blocks.Any(b => b.IsBreak) && LunchBreak.OverlapsWindow(workStart, workEnd))
        {
            var (breakStart, breakEnd) = LunchBreak.Detect(blocks, workEvents);
            if (breakStart < workStart) breakStart = workStart;
            if (breakEnd > workEnd) breakEnd = workEnd;
            if (breakStart < breakEnd)
                blocks = ResolveOverlaps([.. blocks, new FixedBlock(breakStart, breakEnd, "Lunch Break", TimeSlotCategory.Break, [], EventDetails.None)]);
        }

        return CloseGapsBeforeTicketManagement(MoveTicketManagementToBreakEnd(blocks.OrderBy(b => b.Start).ToList()), workEvents, workStart);
    }

    /// <summary>
    /// Ticket management after the lunch break is done first: the block moves to the break end and later
    /// browser blocks (reviews, ticket creation) move back behind it. Fixed meetings keep their time; if one
    /// overlaps the new position, the block stays where it is.
    /// </summary>
    private static List<FixedBlock> MoveTicketManagementToBreakEnd(List<FixedBlock> sortedBlocks)
    {
        var lunch = sortedBlocks.FirstOrDefault(b => b.IsBreak);
        var ticketBlock = lunch == null ? null : sortedBlocks.FirstOrDefault(b => b.Category == TimeSlotCategory.RedmineTickets && b.Start > lunch.End);
        if (lunch == null || ticketBlock == null)
            return sortedBlocks;

        var moved = ticketBlock with { Start = lunch.End, End = lunch.End.Add(ticketBlock.End - ticketBlock.Start) };
        if (sortedBlocks.Any(b => b.IsFixedMeeting && b.Start < moved.End && b.End > moved.Start))
            return sortedBlocks;

        Log.Debug("Moved ticket management from {OldStart} to the break end {NewStart}", ticketBlock.Start, moved.Start);
        var others = sortedBlocks.Where(b => !ReferenceEquals(b, ticketBlock)).ToList();
        var result = others.Where(b => b.Start < moved.Start).Append(moved).ToList();
        var previousEnd = moved.End;

        foreach (var block in others.Where(b => b.Start >= moved.Start))
        {
            var current = block;
            if (current.IsFlexible && current.Start < previousEnd)
            {
                // Keep the duration, but never run into the next fixed meeting
                current = current with { Start = previousEnd, End = previousEnd.Add(current.End - current.Start) };
                var nextFixed = others.FirstOrDefault(b => b.IsFixedMeeting && b.Start >= previousEnd);
                if (nextFixed != null && current.End > nextFixed.Start)
                    current = current with { End = nextFixed.Start };
                if (current.End <= current.Start)
                {
                    Log.Debug("Dropping {Subject}: no room left after moving ticket management", current.Subject);
                    continue;
                }
            }

            result.Add(current);
            if (current.End > previousEnd)
                previousEnd = current.End;
        }

        return result;
    }

    private const int MaxTicketManagementGapMinutes = 15;

    /// <summary>
    /// A ticket management block summarizes half a day of Redmine visits, so its start (the first visit, rounded)
    /// is approximate. If it starts at most a quarter hour after the previous block or the work start, without any
    /// work in between, it moves up to close the gap instead of leaving a filler slot.
    /// </summary>
    private static List<FixedBlock> CloseGapsBeforeTicketManagement(List<FixedBlock> sortedBlocks, List<Event> workEvents, TimeOnly workStart)
    {
        var result = new List<FixedBlock>(sortedBlocks.Count);
        var previousEnd = workStart;

        foreach (var block in sortedBlocks)
        {
            var current = block;
            var gapStart = previousEnd;
            if (current.Category == TimeSlotCategory.RedmineTickets
                && current.Start > gapStart
                && (current.Start - gapStart).TotalMinutes <= MaxTicketManagementGapMinutes
                && !workEvents.Any(e => TimeOnly.FromDateTime(e.Timestamp) >= gapStart && TimeOnly.FromDateTime(e.Timestamp) < current.Start))
            {
                Log.Debug("Moved ticket management from {OldStart} to {NewStart} to close the gap", current.Start, gapStart);
                current = current with { Start = gapStart, End = gapStart.Add(current.End - current.Start) };
            }

            result.Add(current);
            if (current.End > previousEnd)
                previousEnd = current.End;
        }

        return result;
    }

    /// <summary>
    /// Pair start/end events into blocks clipped to the working hours, plus the reported lunch break
    /// </summary>
    private static List<FixedBlock> ExtractBlocks(List<Event> events, TimeOnly workStart, TimeOnly workEnd)
    {
        var blocks = new List<FixedBlock>();

        if (CreateReportedLunchBreak(events, workStart, workEnd) is { } lunch)
            blocks.Add(lunch);

        var usedEnds = new HashSet<Event>(ReferenceEqualityComparer.Instance);
        var starts = events
            .Where(e => e.EventType is EventType.CalendarMeetingStart or EventType.ReviewStart or EventType.TicketStart or EventType.TicketCreationStart)
            .Where(e => TimeOnly.FromDateTime(e.Timestamp) < workEnd);

        foreach (var startEvent in starts)
        {
            // Each end event may only close one start (same-subject meetings can overlap/recur)
            var endEvent = FindEndEvent(startEvent, events, usedEnds);
            if (endEvent == null)
                continue;
            usedEnds.Add(endEvent);

            var start = TimeOnly.FromDateTime(startEvent.Timestamp);
            var end = TimeOnly.FromDateTime(endEvent.Timestamp);
            if (end <= workStart || start >= workEnd)
                continue;

            // Midnight-crossing end (e.g. 00:00) means "until end of day"
            if (endEvent.Timestamp.Date > startEvent.Timestamp.Date)
                end = workEnd;

            blocks.Add(new FixedBlock(
                start < workStart ? workStart : start,
                end > workEnd ? workEnd : end,
                startEvent.Description ?? "Meeting",
                TimeSlotCategoryExtensions.ParseEventType(startEvent.EventType),
                startEvent.Tickets,
                startEvent.Details));
        }

        return ResolveOverlaps(blocks).OrderBy(b => b.Start).ToList();
    }

    private static FixedBlock? CreateReportedLunchBreak(List<Event> events, TimeOnly workStart, TimeOnly workEnd)
    {
        var lunchStart = events.FirstOrDefault(e => e.EventType == EventType.LunchBreakStart);
        var lunchEnd = events.FirstOrDefault(e => e.EventType == EventType.LunchBreakEnd);
        if (lunchStart == null || lunchEnd == null)
            return null;

        var start = TimeOnly.FromDateTime(lunchStart.Timestamp);
        var end = TimeOnly.FromDateTime(lunchEnd.Timestamp);
        if (start < workStart || end > workEnd)
            return null;

        var minEnd = start.AddMinutes(LunchBreak.MinMinutes);
        Log.Debug("Added lunch break to schedule: {Start} - {End}", start, end);
        return new FixedBlock(start, end > minEnd ? end : minEnd, "Lunch Break", TimeSlotCategory.Break, [], EventDetails.None);
    }

    public static Event? FindEndEvent(Event startEvent, List<Event> events, HashSet<Event> usedEnds)
    {
        var endType = startEvent.EventType switch
        {
            EventType.ReviewStart => EventType.ReviewEnd,
            EventType.TicketStart => EventType.TicketEnd,
            EventType.TicketCreationStart => EventType.TicketCreationEnd,
            _ => EventType.CalendarMeetingEnd
        };

        return events
            .Where(e => e.EventType == endType
                && e.Description == startEvent.Description
                && (startEvent.EventType != EventType.TicketCreationStart || e.Ticket == startEvent.Ticket)
                && e.Timestamp >= startEvent.Timestamp
                && !usedEnds.Contains(e))
            .MinBy(e => e.Timestamp);
    }

    /// <summary>
    /// Make blocks non-overlapping:
    /// 1. The break is moved into a free gap of the break window (or dropped if none fits).
    /// 2. Fixed meetings keep their start; an earlier meeting is truncated at the start of the next one.
    /// 3. Flexible ticket blocks start after the previous block and are capped at the next fixed meeting,
    ///    or dropped if no room is left.
    /// </summary>
    private static List<FixedBlock> ResolveOverlaps(List<FixedBlock> blocks)
    {
        if (blocks.Count <= 1)
            return blocks;

        var sorted = blocks.OrderBy(b => b.Start).ToList();

        var breakIndex = sorted.FindIndex(b => b.IsBreak);
        if (breakIndex >= 0)
        {
            var fitted = LunchBreak.Fit(sorted[breakIndex], sorted.Where((_, i) => i != breakIndex).ToList());
            if (fitted == null)
                sorted.RemoveAt(breakIndex);
            else
                sorted[breakIndex] = fitted;
        }

        var resolved = new List<FixedBlock>();
        var previousEnd = TimeOnly.MinValue;

        for (var i = 0; i < sorted.Count; i++)
        {
            var current = sorted[i];
            var start = current.Start;
            var end = current.End;

            if (!current.IsBreak)
            {
                if (current.IsFlexible && start < previousEnd)
                    start = previousEnd;

                var nextFixed = sorted.Skip(i + 1).FirstOrDefault(b => b.IsFixedMeeting);
                if (nextFixed != null && end > nextFixed.Start)
                {
                    Log.Debug("Truncating '{Subject}' end from {OldEnd} to {NewEnd} due to overlap with '{Next}'",
                        current.Subject, end, nextFixed.Start, nextFixed.Subject);
                    end = nextFixed.Start;
                }
            }

            if (end <= start)
            {
                Log.Debug("Dropping {Subject}: no room left", current.Subject);
                continue;
            }

            resolved.Add(current with { Start = start, End = end });
            previousEnd = end;
        }

        return resolved;
    }
}

using FillMyADT.Helper;
using FillMyADT.Services;
using System.Collections.ObjectModel;

namespace FillMyADT.Models;

/// <summary>
/// Represents a single event from any source
/// </summary>
public record Event
{
    /// <summary>
    /// Name of the event source (e.g., "Windows Events", "Git History - MP2.Gast")
    /// </summary>
    public required string Source { get; init; }

    /// <summary>
    /// Event timestamp
    /// </summary>
    public required DateTime Timestamp { get; init; }

    /// <summary>
    /// Type or category of the event (e.g., "Startup", "Shutdown", "Commit")
    /// </summary>
    public required EventType EventType { get; init; }

    /// <summary>
    /// Detailed description of the event
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// Ticket numbers without '#' (Git: from message or branch; Edge: viewed tickets)
    /// </summary>
    public IReadOnlyList<string> Tickets
    {
        get;
        init => field = TicketParser.Normalize(value);
    } = [];

    /// <summary>
    /// The first ticket, for events that refer to a single ticket (Git, TFS)
    /// </summary>
    public string? Ticket => Tickets.Count > 0 ? Tickets[0] : null;

    /// <summary>
    /// Git repository name
    /// </summary>
    public string? Repository { get; init; }

    /// <summary>
    /// Git branch (checked out, rebased, or the commit's branch)
    /// </summary>
    public string? Branch { get; init; }

    /// <summary>
    /// Full hash of a commit from the reflog
    /// </summary>
    public string? CommitHash { get; init; }

    /// <summary>
    /// Branch switch that is a rebase step rather than a real checkout
    /// </summary>
    public bool IsRebase { get; init; }

    /// <summary>
    /// Informational details (URLs, page titles, lunch detection, Teams link, ...), for display and keyword search only
    /// </summary>
    public IReadOnlyDictionary<string, string> Details { get; init; } = EventDetails.None;
}

/// <summary>
/// Helpers for <see cref="Event.Details"/> and <see cref="TimeSlot.Details"/>
/// </summary>
public static class EventDetails
{
    public static IReadOnlyDictionary<string, string> None { get; } = ReadOnlyDictionary<string, string>.Empty;
}

public enum EventType
{
    CalendarMeetingStart,
    CalendarMeetingEnd,
    LunchBreakEnd,
    LunchBreakStart,
    SpecialWholeDayHoliday,
    SpecialWholeDayZeitausgleich,
    Boot,
    Shutdown,
    SpecialWholeDayHomeoffice,
    ReviewStart,
    ReviewEnd,
    None,
    BranchSwitch,
    Commit,
    TicketEnd,
    TicketStart,
    TicketCreationStart,
    TicketCreationEnd
}

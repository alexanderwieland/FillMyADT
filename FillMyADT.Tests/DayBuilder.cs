using FillMyADT.Models;
using System.Globalization;

namespace FillMyADT.Tests;

/// <summary>
/// Fluent builder for the aggregated input events of a single day. Times are "HH:mm" or "HH:mm:ss".
/// </summary>
public sealed class DayBuilder(DateOnly date)
{
    private readonly List<Event> _events = [];

    public DateOnly Date { get; } = date;

    /// <summary>
    /// Culture-independent "HH:mm" / "HH:mm:ss" parsing for test data
    /// </summary>
    public static TimeOnly Time(string time) => TimeOnly.Parse(time, CultureInfo.InvariantCulture);

    public DateTime At(string time) => Date.ToDateTime(Time(time));

    public DayBuilder Boot(string time) => Add(new Event { Source = "Windows Events", Timestamp = At(time), EventType = EventType.Boot });

    public DayBuilder Shutdown(string time) => Add(new Event { Source = "Windows Events", Timestamp = At(time), EventType = EventType.Shutdown });

    public DayBuilder Lunch(string start, string end) =>
        Add(new Event { Source = "Windows Events", Timestamp = At(start), EventType = EventType.LunchBreakStart })
            .Add(new Event { Source = "Windows Events", Timestamp = At(end), EventType = EventType.LunchBreakEnd });

    public DayBuilder Meeting(string start, string end, string subject) =>
        Pair(start, end, EventType.CalendarMeetingStart, EventType.CalendarMeetingEnd, "Outlook Calendar", subject, []);

    public DayBuilder Commit(string time, string message, string? ticket = null, string? branch = null, string? repository = null) =>
        Add(Git(time, EventType.Commit, message, ticket, branch, repository));

    /// <summary>
    /// A checkout; the description is git's reflog text unless given (detached checkouts need the real one)
    /// </summary>
    public DayBuilder Checkout(string time, string branch, string? ticket = null, string? description = null, string? repository = null, string from = "previous") =>
        Add(Git(time, EventType.BranchSwitch, description ?? $"checkout: moving from {from} to {branch}", ticket, branch, repository));

    public DayBuilder Rebase(string time, string branch, string? ticket, string description) =>
        Add(Git(time, EventType.BranchSwitch, description, ticket, branch, repository: null) with { IsRebase = true });

    /// <summary>
    /// A Redmine ticket management block (half-day summary of viewed tickets)
    /// </summary>
    public DayBuilder RedmineTickets(string start, string end, params string[] tickets) =>
        Pair(start, end, EventType.TicketStart, EventType.TicketEnd, "Edge Browser", $"Redmine Tickets ({tickets.Length} tickets)", tickets);

    public DayBuilder Review(string start, string end, string ticket, string subject) =>
        Pair(start, end, EventType.ReviewStart, EventType.ReviewEnd, "Edge Browser", subject, [ticket]);

    public DayBuilder TicketCreation(string start, string end, string ticket) =>
        Pair(start, end, EventType.TicketCreationStart, EventType.TicketCreationEnd, "Edge Browser", "Ticketerstellung und Beschreibung", [ticket]);

    public DayBuilder HomeofficeDay() => WholeDay(EventType.SpecialWholeDayHomeoffice, "apw - Homeoffice");

    public DayBuilder HolidayDay() => WholeDay(EventType.SpecialWholeDayHoliday, "Urlaub");

    public DayBuilder ZeitausgleichDay() => WholeDay(EventType.SpecialWholeDayZeitausgleich, "ZA");

    public DayBuilder With(IEnumerable<Event> events)
    {
        _events.AddRange(events);
        return this;
    }

    public IReadOnlyList<Event> Build() => _events.ToList();

    private Event Git(string time, EventType type, string description, string? ticket, string? branch, string? repository) => new()
    {
        Source = repository is null ? "Git History" : $"Git History - {repository}",
        Timestamp = At(time),
        EventType = type,
        Description = description,
        Tickets = ticket is null ? [] : [ticket],
        Branch = branch,
        Repository = repository
    };

    private DayBuilder WholeDay(EventType type, string subject) =>
        Add(new Event { Source = "Outlook Calendar", Timestamp = At("00:00"), EventType = type, Description = subject });

    private DayBuilder Pair(string start, string end, EventType startType, EventType endType, string source, string description, IReadOnlyList<string> tickets) =>
        Add(new Event { Source = source, Timestamp = At(start), EventType = startType, Description = description, Tickets = tickets })
            .Add(new Event { Source = source, Timestamp = At(end), EventType = endType, Description = description, Tickets = tickets });

    private DayBuilder Add(Event evt)
    {
        _events.Add(evt);
        return this;
    }
}

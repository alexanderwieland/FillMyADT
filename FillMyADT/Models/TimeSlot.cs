using FillMyADT.Helper;
using FillMyADT.Services;

namespace FillMyADT.Models;

/// <summary>
/// Represents a time slot for daily activity tracking
/// </summary>
public record TimeSlot
{
    /// <summary>
    /// Date of the time slot
    /// </summary>
    public required DateOnly Date { get; init; }

    /// <summary>
    /// Start time of the time slot
    /// </summary>
    public required TimeOnly StartTime { get; init; }

    /// <summary>
    /// End time of the time slot
    /// </summary>
    public required TimeOnly EndTime { get; init; }

    /// <summary>
    /// Ticket numbers without '#'
    /// </summary>
    public IReadOnlyList<string> Tickets
    {
        get;
        init => field = TicketParser.Normalize(value);
    } = [];

    /// <summary>
    /// Tickets for display and export, e.g. "#37259" or "#37259, #42808"; null without tickets
    /// </summary>
    public string? TicketNr => TicketParser.Format(Tickets);

    /// <summary>
    /// Description/text for the time slot
    /// </summary>
    public required string Text { get; init; }

    /// <summary>
    /// Location for the time slot (to be added later)
    /// </summary>
    public Location Location { get; set; } = Location.WV;

    /// <summary>
    /// Git repository of the work (work slots only)
    /// </summary>
    public string? Repository { get; init; }

    /// <summary>
    /// Git branch of the work (work slots only)
    /// </summary>
    public string? Branch { get; init; }

    /// <summary>
    /// Informational details of the source event (URLs, page titles, Teams link, ...), for display and keyword search only
    /// </summary>
    public IReadOnlyDictionary<string, string> Details { get; init; } = EventDetails.None;

    /// <summary>
    /// Source of the time slot, derived from the category (e.g. "Git", "Outlook", "Edge Browser", "Windows")
    /// </summary>
    public string Source => Category.GetSourceName();

    /// <summary>
    /// Category of the time slot
    /// </summary>
    public TimeSlotCategory Category { get; init; } = TimeSlotCategory.Other;

    /// <summary>
    /// Duration of the time slot
    /// </summary>
    public TimeSpan Duration => EndTime - StartTime;

    /// <summary>
    /// Get CSS class for styling based on category
    /// </summary>
    public string CssClass => Category.GetCssClass();
}

public enum Location
{
    WV,
    HOME,
    ABW
}
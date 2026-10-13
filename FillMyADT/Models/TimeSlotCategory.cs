namespace FillMyADT.Models;

/// <summary>
/// Categories for time slot classification
/// </summary>
public enum TimeSlotCategory
{
    /// <summary>
    /// System startup/boot period
    /// </summary>
    Startup,

    /// <summary>
    /// Active work period, aka Git
    /// </summary>
    Work,

    /// <summary>
    /// Meeting or calendar event (Outlook)
    /// </summary>
    Meeting,

    /// <summary>
    /// Break period (lunch, coffee, etc.)
    /// </summary>
    Break,

    /// <summary>
    /// Redmine ticket management
    /// </summary>
    RedmineTickets,

    /// <summary>
    /// TFS work item or pull request
    /// </summary>
    TfsWork,

    /// <summary>
    /// Home office day
    /// </summary>
    Homeoffice,

    /// <summary>
    /// Holiday or vacation day
    /// </summary>
    Urlaub,

    /// <summary>
    /// Time compensation day (Zeitausgleich)
    /// </summary>
    Zeitausgleich,

    /// <summary>
    /// Uncategorized or unknown
    /// </summary>
    Other,

    /// <summary>
    /// Creating and describing a new Redmine ticket
    /// </summary>
    TicketCreation
}

/// <summary>
/// Extension methods for TimeSlotCategory
/// </summary>
public static class TimeSlotCategoryExtensions
{
    /// <summary>
    /// Get CSS class name for styling
    /// </summary>
    public static string GetCssClass(this TimeSlotCategory category) => category switch
    {
        TimeSlotCategory.Startup => "category-startup",
        TimeSlotCategory.Work => "category-work",
        TimeSlotCategory.Meeting => "category-meeting",
        TimeSlotCategory.Break => "category-break",
        TimeSlotCategory.RedmineTickets or TimeSlotCategory.TicketCreation => "category-redmine",
        TimeSlotCategory.TfsWork => "category-tfs",
        TimeSlotCategory.Homeoffice => "category-homeoffice",
        TimeSlotCategory.Urlaub => "category-holiday",
        _ => "category-default"
    };

    /// <summary>
    /// Name of the source a slot of this category comes from (shown as badge)
    /// </summary>
    public static string GetSourceName(this TimeSlotCategory category) => category switch
    {
        TimeSlotCategory.Startup => "Windows",
        TimeSlotCategory.Work => "Git",
        TimeSlotCategory.Meeting or TimeSlotCategory.Homeoffice or TimeSlotCategory.Urlaub or TimeSlotCategory.Zeitausgleich => "Outlook",
        TimeSlotCategory.Break => "System",
        TimeSlotCategory.RedmineTickets or TimeSlotCategory.TfsWork or TimeSlotCategory.TicketCreation => "Edge Browser",
        _ => "Unknown"
    };

    public static TimeSlotCategory ParseEventType(EventType eventType) => eventType switch
    {
        EventType.Boot => TimeSlotCategory.Startup,
        EventType.Shutdown or EventType.BranchSwitch or EventType.Commit => TimeSlotCategory.Work,
        EventType.CalendarMeetingStart or EventType.CalendarMeetingEnd => TimeSlotCategory.Meeting,
        EventType.TicketStart or EventType.TicketEnd => TimeSlotCategory.RedmineTickets,
        EventType.TicketCreationStart or EventType.TicketCreationEnd => TimeSlotCategory.TicketCreation,
        EventType.LunchBreakStart or EventType.LunchBreakEnd => TimeSlotCategory.Break,
        EventType.SpecialWholeDayHoliday => TimeSlotCategory.Urlaub,
        EventType.SpecialWholeDayZeitausgleich => TimeSlotCategory.Zeitausgleich,
        EventType.SpecialWholeDayHomeoffice => TimeSlotCategory.Homeoffice,
        EventType.ReviewStart or EventType.ReviewEnd => TimeSlotCategory.TfsWork,
        _ => TimeSlotCategory.Other
    };
}

using FillMyADT.Helper;
using FillMyADT.Models;

namespace FillMyADT.Services.BrowserHistory;

/// <summary>
/// Hosts of the ticket systems whose browser history is turned into time slots
/// </summary>
internal static class TicketSites
{
    public const string Redmine = "redmine.mp2.at";
    public const string Tfs = "tfs.mp2.at";
}

/// <summary>
/// Creates the start/end event pairs for browser activity blocks
/// </summary>
internal sealed class BrowserEventFactory(string sourceName)
{
    public Event[] CreatePair(DateTime start, DateTime end, EventType startType, EventType endType,
        string description, IReadOnlyList<string> tickets, Dictionary<string, string> details) =>
    [
        new Event { Source = sourceName, Timestamp = start, EventType = startType, Description = description, Tickets = tickets, Details = details },
        new Event { Source = sourceName, Timestamp = end, EventType = endType, Description = description, Tickets = tickets, Details = details }
    ];

    /// <summary>
    /// Url1..UrlN detail entries
    /// </summary>
    public static void AddUrls(Dictionary<string, string> details, IEnumerable<string> urls)
    {
        var index = 1;
        foreach (var url in urls)
            details[$"Url{index++}"] = url;
    }

    /// <summary>
    /// PageTitle1..PageTitle5 detail entries of the distinct non-empty titles
    /// </summary>
    public static void AddPageTitles(Dictionary<string, string> details, IEnumerable<string?> titles)
    {
        var index = 1;
        foreach (var title in titles.Where(title => !string.IsNullOrWhiteSpace(title)).Distinct().Take(5))
            details[$"PageTitle{index++}"] = title!;
    }

    public static DateTime RoundToNearestQuarter(DateTime time) =>
        time.Date.Add(TimeHelper.RoundNearest(TimeOnly.FromDateTime(time), 15).ToTimeSpan());
}

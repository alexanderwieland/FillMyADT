using FillMyADT.Models;

namespace FillMyADT.Services.BrowserHistory;

/// <summary>
/// Summarizes viewed Redmine tickets per half-day into one "Ticketmanagement" block:
/// 15 minutes for fewer than 5 different tickets, else 30 minutes
/// </summary>
internal static class RedmineTicketBrowsing
{
    public static IEnumerable<Event> ToEvents(List<(BrowserVisit Visit, string Ticket)> visits, BrowserEventFactory factory)
    {
        foreach (var halfDay in visits.GroupBy(v => (v.Visit.VisitTime.Date, HalfDay: v.Visit.VisitTime.Hour < 12 ? "AM" : "PM")))
        {
            var tickets = halfDay.Select(v => v.Ticket).Distinct().Order().ToList();
            var durationMinutes = tickets.Count < 5 ? 15 : 30;
            var start = BrowserEventFactory.RoundToNearestQuarter(halfDay.Min(v => v.Visit.VisitTime));

            var details = new Dictionary<string, string>
            {
                ["VisitCount"] = halfDay.Count().ToString(),
                ["HalfDay"] = halfDay.Key.HalfDay,
                ["Domain"] = TicketSites.Redmine
            };
            BrowserEventFactory.AddUrls(details, halfDay.Select(v => v.Visit.Url).Distinct().Take(5));
            BrowserEventFactory.AddPageTitles(details, halfDay.Select(v => v.Visit.Title));

            foreach (var e in factory.CreatePair(start, start.AddMinutes(durationMinutes),
                EventType.TicketStart, EventType.TicketEnd, $"Redmine Tickets ({tickets.Count} tickets)", tickets, details))
                yield return e;
        }
    }
}

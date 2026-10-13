using FillMyADT.Helper;
using FillMyADT.Models;
using Serilog;

namespace FillMyADT.Services.BrowserHistory;

/// <summary>
/// Detects creating a new Redmine ticket: the "Neues Ticket" form followed within 30 minutes by the page of a
/// ticket newer than any seen before. Further visits of that ticket shortly after count as describing it.
/// Each creation becomes a 15 minute block (30 if it took longer than 15 minutes).
/// </summary>
internal static class RedmineTicketCreation
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(RedmineTicketCreation));

    private static readonly TimeSpan MaxFormToTicket = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan MaxGapBetweenVisits = TimeSpan.FromMinutes(20);

    public sealed record Creation(BrowserVisit Form, string Ticket, List<BrowserVisit> Visits);

    public static List<Creation> Find(List<BrowserVisit> visits)
    {
        var creations = new List<Creation>();
        BrowserVisit? pendingForm = null;
        Creation? active = null;
        long highestTicket = 0;

        foreach (var visit in visits.OrderBy(v => v.VisitTime))
        {
            if (!Uri.TryCreate(visit.Url, UriKind.Absolute, out var uri)
                || !uri.Host.Equals(TicketSites.Redmine, StringComparison.OrdinalIgnoreCase))
                continue;

            if (IsNewTicketForm(visit, uri))
            {
                pendingForm = visit;
                active = null;
                continue;
            }

            var ticket = TicketParser.FromBrowserUrl(visit.Url) ?? TicketParser.FromText(visit.Title);
            if (ticket == null || !long.TryParse(ticket, out var number))
                continue;

            if (pendingForm != null)
            {
                // Only a ticket newer than all seen before can be the one just created
                if (IsSameDayWithin(pendingForm, visit, MaxFormToTicket) && number > highestTicket)
                {
                    active = new Creation(pendingForm, ticket, [pendingForm, visit]);
                    creations.Add(active);
                }
                pendingForm = null;
            }
            else if (active != null)
            {
                if (ticket == active.Ticket && IsSameDayWithin(active.Form, visit, MaxFormToTicket)
                    && visit.VisitTime - active.Visits[^1].VisitTime <= MaxGapBetweenVisits)
                    active.Visits.Add(visit);
                else
                    active = null;
            }

            highestTicket = Math.Max(highestTicket, number);
        }

        return creations;
    }

    public static IEnumerable<Event> ToEvents(List<Creation> creations, BrowserEventFactory factory)
    {
        foreach (var creation in creations)
        {
            var elapsed = creation.Visits[^1].VisitTime - creation.Form.VisitTime;
            var minutes = elapsed > TimeSpan.FromMinutes(15) ? 30 : 15;
            var start = BrowserEventFactory.RoundToNearestQuarter(creation.Form.VisitTime);
            var details = new Dictionary<string, string>
            {
                ["Domain"] = TicketSites.Redmine,
                ["VisitCount"] = creation.Visits.Count.ToString()
            };
            BrowserEventFactory.AddUrls(details, creation.Visits.Select(v => v.Url).Distinct().Take(5));
            BrowserEventFactory.AddPageTitles(details, creation.Visits.Select(v => v.Title));
            Log.Information("Redmine ticket creation {Ticket} at {Start}: {Minutes} minutes from {Visits} visits",
                creation.Ticket, start, minutes, creation.Visits.Count);

            foreach (var e in factory.CreatePair(start, start.AddMinutes(minutes),
                EventType.TicketCreationStart, EventType.TicketCreationEnd,
                "Ticketerstellung und Beschreibung", [creation.Ticket], details))
                yield return e;
        }
    }

    private static bool IsNewTicketForm(BrowserVisit visit, Uri uri) =>
        visit.Title?.StartsWith("Neues Ticket -", StringComparison.OrdinalIgnoreCase) == true
        && uri.AbsolutePath.EndsWith("/issues/new", StringComparison.OrdinalIgnoreCase);

    private static bool IsSameDayWithin(BrowserVisit first, BrowserVisit later, TimeSpan maxDistance) =>
        later.VisitTime.Date == first.VisitTime.Date && later.VisitTime - first.VisitTime <= maxDistance;
}

using FillMyADT.Models;
using Serilog;

namespace FillMyADT.Services.BrowserHistory;

/// <summary>
/// Turns TFS visits into review sessions per ticket and day. Each 15-minute block containing at least one visit
/// counts as worked; adjacent blocks merge into one session. Tickets touched in fewer than the minimum number of
/// blocks per day are treated as glances and dropped. Browser dwell time is ignored because an open tab does not
/// mean active work.
/// </summary>
internal static class TfsReviewSessions
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(TfsReviewSessions));

    private const int BlockMinutes = 15;

    public static IEnumerable<Event> ToEvents(List<(BrowserVisit Visit, string Ticket)> visits, BrowserEventFactory factory,
        int minBlocks, bool includePageTitle)
    {
        foreach (var ticketDay in visits.GroupBy(v => (v.Visit.VisitTime.Date, v.Ticket)))
        {
            var ticket = ticketDay.Key.Ticket;
            var blocks = ticketDay
                .Select(v => v.Visit)
                .GroupBy(v => FloorToBlock(v.VisitTime))
                .OrderBy(b => b.Key)
                .ToList();

            if (blocks.Count < minBlocks)
            {
                Log.Debug("TFS ticket {Ticket} on {Date:d}: ignored as glance ({Blocks} block)", ticket, ticketDay.Key.Date, blocks.Count);
                continue;
            }

            var title = ticketDay
                .Select(v => v.Visit.Title)
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .MaxBy(t => t!.Length);
            var description = includePageTitle && title != null ? $"#{ticket}: {title}" : $"#{ticket}";

            foreach (var run in SplitIntoRuns(blocks))
            {
                var sessionVisits = run.SelectMany(b => b).ToList();
                var start = run[0].Key;
                var end = run[^1].Key.AddMinutes(BlockMinutes);

                var details = new Dictionary<string, string>
                {
                    ["Domain"] = Uri.TryCreate(sessionVisits[0].Url, UriKind.Absolute, out var uri) ? uri.Host : "unknown",
                    ["VisitCount"] = sessionVisits.Count.ToString()
                };
                BrowserEventFactory.AddUrls(details, sessionVisits.Select(v => v.Url).Distinct().Take(3));
                if (title != null)
                    details["PageTitle"] = title;

                foreach (var e in factory.CreatePair(start, end, EventType.ReviewStart, EventType.ReviewEnd, description, [ticket], details))
                    yield return e;
            }
        }
    }

    private static DateTime FloorToBlock(DateTime time) =>
        time.Date.AddMinutes((int)time.TimeOfDay.TotalMinutes / BlockMinutes * BlockMinutes);

    /// <summary>
    /// Split ordered blocks into runs of directly adjacent blocks
    /// </summary>
    private static List<List<IGrouping<DateTime, BrowserVisit>>> SplitIntoRuns(List<IGrouping<DateTime, BrowserVisit>> orderedBlocks)
    {
        var runs = new List<List<IGrouping<DateTime, BrowserVisit>>>();
        foreach (var block in orderedBlocks)
        {
            if (runs.Count == 0 || block.Key != runs[^1][^1].Key.AddMinutes(BlockMinutes))
                runs.Add([]);
            runs[^1].Add(block);
        }
        return runs;
    }
}

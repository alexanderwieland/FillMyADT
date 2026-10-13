using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using FillMyADT.Services.BrowserHistory;
using Serilog;
using System.Diagnostics;
using System.IO;

namespace FillMyADT.Services.EventSources;

/// <summary>
/// Event source that reads Microsoft Edge browser history and turns ticket system visits into blocks:
/// Redmine ticket creation (<see cref="RedmineTicketCreation"/>), Redmine ticket management
/// (<see cref="RedmineTicketBrowsing"/>) and TFS reviews (<see cref="TfsReviewSessions"/>).
/// </summary>
public class EdgeEventSource : IEventSource
{
    private static readonly ILogger Log = Serilog.Log.ForContext<EdgeEventSource>();

    private readonly EdgeEventSourceConfig _config;
    private readonly BrowserEventFactory _eventFactory;

    public const string SourceName = "Edge Browser";

    public string Name => SourceName;

    public string Icon => "img/sources/edge.svg";

    public EdgeEventSource(EdgeEventSourceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _eventFactory = new BrowserEventFactory(Name);
        Log.Information("EdgeEventSource initialized");
    }

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.IsEnabled)
            return Task.FromResult(false);

        var historyPath = Path.Combine(_config.ProfilePath, "History");
        var isAvailable = File.Exists(historyPath);
        if (!isAvailable)
            Log.Warning("Edge history database not found at {Path}", historyPath);

        return Task.FromResult(isAvailable);
    }

    public async Task<IEnumerable<Event>> GetEventsAsync(DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default)
    {
        if (!_config.IsEnabled)
            return [];

        var stopwatch = Stopwatch.StartNew();

        try
        {
            var visits = await EdgeHistoryReader.ReadHistoryAsync(_config.ProfilePath, startDate, endDate, _config.MaxVisitsPerQuery, cancellationToken);

            // Creation redirects can be shorter than the normal dwell-time filter
            var creations = RedmineTicketCreation.Find(FilterVisits(visits, includeShortVisits: true));
            var creationVisits = creations.SelectMany(c => c.Visits).ToHashSet();

            var filteredVisits = FilterVisits(visits);
            var (redmine, tfs) = ClassifyTicketVisits(filteredVisits.Where(v => !creationVisits.Contains(v)).ToList());
            Log.Information("Processing visits: {RedmineCount} Redmine, {TfsCount} TFS", redmine.Count, tfs.Count);

            List<Event> events =
            [
                .. RedmineTicketCreation.ToEvents(creations, _eventFactory),
                .. RedmineTicketBrowsing.ToEvents(redmine, _eventFactory),
                .. TfsReviewSessions.ToEvents(tfs, _eventFactory, _config.TfsMinBlocks, _config.IncludePageTitle)
            ];

            Log.Information("EdgeEventSource: Found {EventCount} events from {VisitCount} visits in {ElapsedMs}ms",
                events.Count, filteredVisits.Count, stopwatch.ElapsedMilliseconds);
            return events.OrderBy(e => e.Timestamp);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "EdgeEventSource: Error reading browser history");
            return [];
        }
    }

    /// <summary>
    /// Visits of the included (and not excluded) domains; short visits only if <paramref name="includeShortVisits"/>
    /// </summary>
    private List<BrowserVisit> FilterVisits(List<BrowserVisit> visits, bool includeShortVisits = false)
    {
        bool UrlMatches(BrowserVisit v, List<string> domains) =>
            domains.Any(d => v.Url.Contains(d, StringComparison.OrdinalIgnoreCase));

        var filtered = visits.Where(v =>
            (includeShortVisits || v.VisitDurationSeconds >= _config.MinVisitDurationSeconds)
            && (_config.IncludeDomains.Count == 0 || UrlMatches(v, _config.IncludeDomains))
            && !UrlMatches(v, _config.ExcludeDomains)).ToList();

        Log.Debug("Filtered {FilteredCount} of {TotalCount} visits", filtered.Count, visits.Count);
        return filtered;
    }

    /// <summary>
    /// Redmine and TFS visits with their ticket number. Redmine tickets come from the title or URL;
    /// TFS URL numbers are internal ids, so only the page title carries the ticket number there.
    /// </summary>
    private static (List<(BrowserVisit Visit, string Ticket)> Redmine, List<(BrowserVisit Visit, string Ticket)> Tfs) ClassifyTicketVisits(List<BrowserVisit> visits)
    {
        var redmine = new List<(BrowserVisit Visit, string Ticket)>();
        var tfs = new List<(BrowserVisit Visit, string Ticket)>();

        foreach (var visit in visits)
        {
            if (visit.Url.Contains(TicketSites.Redmine, StringComparison.OrdinalIgnoreCase))
            {
                if ((TicketParser.FromText(visit.Title) ?? TicketParser.FromBrowserUrl(visit.Url)) is { } ticket)
                    redmine.Add((visit, ticket));
            }
            else if (visit.Url.Contains(TicketSites.Tfs, StringComparison.OrdinalIgnoreCase))
            {
                if (TicketParser.FromText(visit.Title) is { } ticket)
                    tfs.Add((visit, ticket));
            }
        }

        return (redmine, tfs);
    }
}

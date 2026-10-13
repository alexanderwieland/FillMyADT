using FillMyADT.Models;
using Serilog;

namespace FillMyADT.Services;

/// <summary>
/// Service that aggregates events from all event sources
/// </summary>
public class EventAggregatorService
{
    private static readonly ILogger Log = Serilog.Log.ForContext<EventAggregatorService>();

    private readonly EventSourceRegistry _registry;

    private IReadOnlyList<IEventSource> _eventSources => _registry.Sources;

    public EventAggregatorService(EventSourceRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        _registry = registry;
        Log.Information("EventAggregatorService initialized with {Count} event sources", _eventSources.Count);
    }

    /// <summary>
    /// Get all events from all available sources for the specified date
    /// </summary>
    public async Task<IReadOnlyList<Event>> GetEventsForDayAsync(DateTime date, CancellationToken cancellationToken = default)
    {
        var startDate = date.Date;
        var endDate = startDate.AddDays(1).AddTicks(-1);
        Log.Information("Aggregating events from {StartDate} to {EndDate}", startDate, endDate);

        // Sources run concurrently; results keep the registry's priority order for equal timestamps (OrderBy is stable)
        var sourceEvents = await Task.WhenAll(_eventSources.Select(source => GetEventsFromSourceAsync(source, startDate, endDate, cancellationToken)));
        var sortedEvents = sourceEvents.SelectMany(e => e).OrderBy(e => e.Timestamp).ToList();

        Log.Information("Aggregated {Count} total events from {SourceCount} sources", sortedEvents.Count, _eventSources.Count);
        return sortedEvents;
    }

    /// <summary>
    /// Get events from a single source (runs in separate thread)
    /// </summary>
    private async Task<IEnumerable<Event>> GetEventsFromSourceAsync(IEventSource source, DateTime startDate, DateTime endDate, CancellationToken cancellationToken)
    {
        try
        {
            if (!await source.IsAvailableAsync(cancellationToken))
            {
                Log.Debug("Event source {SourceName} is not available", source.Name);
                return [];
            }

            Log.Debug("Reading events from {SourceName}", source.Name);
            var events = await source.GetEventsAsync(startDate, endDate, cancellationToken);
            var eventList = events.ToList();

            Log.Information("Retrieved {Count} events from {SourceName}", eventList.Count, source.Name);
            return eventList;
        }
        catch (OperationCanceledException)
        {
            Log.Information("Event retrieval from {SourceName} was cancelled", source.Name);
            return [];
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error retrieving events from {SourceName}", source.Name);
            return [];
        }
    }

    /// <summary>
    /// Get all available event sources
    /// </summary>
    public async Task<IReadOnlyList<IEventSource>> GetAvailableSourcesAsync(CancellationToken cancellationToken = default)
    {
        var results = await Task.WhenAll(_eventSources.Select(async source =>
        {
            try
            {
                return await source.IsAvailableAsync(cancellationToken) ? source : null;
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "Error checking availability of {SourceName}", source.Name);
                return null;
            }
        }));

        var availableSources = results.OfType<IEventSource>().ToList();
        Log.Debug("Available event sources: {Sources}", string.Join(", ", availableSources.Select(s => s.Name)));
        return availableSources;
    }
}

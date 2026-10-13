using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using FillMyADT.Services.TimeSlots;
using Serilog;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;

namespace FillMyADT.Services.EventSources;

/// <summary>
/// Event source that reads the Windows System event log to create the daily skeleton:
/// work start, lunch break and work end. It builds "awake" intervals from sleep/wake
/// transitions, ignores very short wake-ups (notifications, maintenance) and derives:
/// - work start = start of the first meaningful awake interval
/// - work end   = end of the last meaningful awake interval (none while the machine is still on)
/// - lunch      = the longest idle gap starting between 11:00 and 14:00 (min 30 min logged)
/// Git and Outlook events fill the gaps.
/// </summary>
public class WindowsEventSource : IEventSource
{
    private static readonly ILogger Log = Serilog.Log.ForContext<WindowsEventSource>();

    private const string KernelPower = "Microsoft-Windows-Kernel-Power";
    private const string KernelGeneral = "Microsoft-Windows-Kernel-General";
    private const string PowerTroubleshooter = "Microsoft-Windows-Power-Troubleshooter";
    private const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss";

    private static readonly TimeSpan DayStart = TimeSpan.FromHours(6);
    // Awake periods shorter than this are ignored (notifications, maintenance wake-ups)
    private static readonly TimeSpan MinAwake = TimeSpan.FromMinutes(5);
    // Idle gaps shorter than this are not considered a lunch break
    private static readonly TimeSpan MinLunchIdle = TimeSpan.FromMinutes(10);
    // Idle gaps (other than lunch) at least this long are reported as shutdown + boot, e.g. commuting home
    private static readonly TimeSpan MinOffPeriod = TimeSpan.FromMinutes(60);
    // Only gaps starting this late count as off periods (left the office); daytime standby (meetings, away from desk) does not
    private static readonly TimeSpan OffPeriodEarliestStart = TimeSpan.FromHours(16);

    private readonly WindowsEventSourceConfig _config;

    public const string SourceName = "Windows Events";

    public string Name => SourceName;

    public string Icon => "img/sources/windows.svg";

    public WindowsEventSource(WindowsEventSourceConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
    }

    public Task<IEnumerable<Event>> GetEventsAsync(DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default)
    {
        if (!_config.IsEnabled)
            return Task.FromResult<IEnumerable<Event>>([]);

        return Task.Run<IEnumerable<Event>>(() =>
        {
            var events = new List<Event>();

            try
            {
                var transitions = ReadTransitions(startDate, endDate, cancellationToken);
                events.AddRange(CreateEventsFromTransitions(transitions, cancellationToken));

                Log.Information("Found {EventCount} daily skeleton events (Boot/Lunch/Shutdown)", events.Count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Error(ex, "Error reading System event log");
            }

            return events.OrderBy(e => e.Timestamp).ToList();
        }, cancellationToken);
    }

    public Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.IsEnabled)
            return Task.FromResult(false);

        try
        {
            return Task.FromResult(EventLog.Exists("System"));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Windows Event Log not available");
            return Task.FromResult(false);
        }
    }

    /// <summary>
    /// Power state change read from the System event log
    /// </summary>
    public enum Transition { None, Sleep, Wake }

    /// <summary>
    /// Build the daily skeleton events (Boot/Lunch/Shutdown) from power transitions, grouped per day
    /// </summary>
    public IReadOnlyList<Event> CreateEventsFromTransitions(IEnumerable<(DateTime Time, Transition Kind)> transitions, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transitions);

        var events = new List<Event>();
        foreach (var day in transitions.GroupBy(t => t.Time.Date).OrderBy(g => g.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Ignore night-time activity (updates, maintenance wake-ups) before 06:00
            var dayTransitions = day
                .Where(t => t.Time.TimeOfDay >= DayStart)
                .OrderBy(t => t.Time)
                .ToList();
            events.AddRange(CreateDayEvents(day.Key, dayTransitions));
        }
        return events.OrderBy(e => e.Timestamp).ToList();
    }

    /// <summary>
    /// Reads only the relevant power events of the requested time range via an XPath query
    /// instead of enumerating the whole System log.
    /// Sleep: Kernel-Power 42 (sleep), 506 (modern standby entered), 109 (shutdown), Kernel-General 13 (OS shutdown).
    /// Wake:  Kernel-Power 507 (modern standby exited), Power-Troubleshooter 1 (resumed), Kernel-General 12 (OS start).
    /// Deliberately ignored: Kernel-General 1 (system time changed, fires at random times) and
    /// Kernel-Power 107 (resume, but stamped with the suspend time).
    /// </summary>
    private static List<(DateTime Time, Transition Kind)> ReadTransitions(DateTime startDate, DateTime endDate, CancellationToken cancellationToken)
    {
        var from = startDate.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var to = endDate.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
        var xpath = $"*[System[Provider[@Name='{KernelPower}' or @Name='{KernelGeneral}' or @Name='{PowerTroubleshooter}']" +
                    $" and TimeCreated[@SystemTime>='{from}' and @SystemTime<='{to}']]]";

        var result = new List<(DateTime Time, Transition Kind)>();
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, xpath));
        for (var record = reader.ReadEvent(); record != null; record = reader.ReadEvent())
        {
            using (record)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (record.TimeCreated is not { } time)
                    continue;
                time = time.ToLocalTime();
                if (time < startDate || time > endDate)
                    continue;
                var kind = Classify(record.ProviderName, record.Id);
                if (kind != Transition.None)
                    result.Add((time, kind));
            }
        }
        return result;
    }

    private static Transition Classify(string source, long id) => (source, id) switch
    {
        (KernelPower, 42 or 506 or 109) => Transition.Sleep,
        (KernelGeneral, 13) => Transition.Sleep,
        (KernelPower, 507) => Transition.Wake,
        (PowerTroubleshooter, 1) => Transition.Wake,
        (KernelGeneral, 12) => Transition.Wake,
        _ => Transition.None
    };

    private List<Event> CreateDayEvents(DateTime date, List<(DateTime Time, Transition Kind)> transitions)
    {
        var awake = GetMeaningfulAwakePeriods(date, transitions);
        if (awake.Count == 0)
        {
            Log.Debug("{Date:yyyy-MM-dd}: no meaningful awake period found in System log", date);
            return [];
        }

        var (workStart, workEnd) = (awake[0].Start, awake[^1].End);
        var idleGaps = awake.Zip(awake.Skip(1), (a, b) => (Start: a.End!.Value, End: b.Start)).ToList();
        var lunchGap = FindLunchGap(date, idleGaps);
        var offPeriods = idleGaps.Where(g => g != lunchGap && IsOffPeriod(g)).ToList();

        Log.Debug("{Date:yyyy-MM-dd}: {Count} awake periods, work {Start:HH:mm}-{End}, lunch idle {LunchStart}-{LunchEnd}, {OffCount} off period(s)",
            date, awake.Count, workStart, workEnd?.ToString("HH:mm") ?? "(open)",
            lunchGap?.Start.ToString("HH:mm") ?? "-", lunchGap?.End.ToString("HH:mm") ?? "-", offPeriods.Count);

        var events = new List<Event> { CreateEvent(workStart, EventType.Boot, "Machine woke up / started") };
        if (workEnd != null)
            events.Add(CreateEvent(workEnd.Value, EventType.Shutdown, "Machine went to sleep / shut down"));
        events.AddRange(CreateLunchBreakEvents(date, lunchGap));
        foreach (var (offStart, offEnd) in offPeriods)
        {
            events.Add(CreateEvent(offStart, EventType.Shutdown, "Machine went to sleep / shut down"));
            events.Add(CreateEvent(offEnd, EventType.Boot, "Machine woke up / started again", new() { ["Resume"] = "true" }));
        }
        return events;
    }

    /// <summary>
    /// Awake periods built from the transitions, without very short wake-ups. If the first transition is a sleep,
    /// the machine was already on at 06:00 - unless a wake follows right away (modern standby logs 506 immediately
    /// before 507 when resuming). An open end means still awake (today) or running past midnight.
    /// </summary>
    private static List<(DateTime Start, DateTime? End)> GetMeaningfulAwakePeriods(DateTime date, List<(DateTime Time, Transition Kind)> transitions)
    {
        var awake = new List<(DateTime Start, DateTime? End)>();
        var alreadyOn = transitions.Count > 0 && transitions[0].Kind == Transition.Sleep
            && !transitions.Skip(1).Any(t => t.Kind == Transition.Wake && t.Time - transitions[0].Time <= TimeSpan.FromMinutes(1));

        DateTime? awakeSince = alreadyOn ? date + DayStart : null;
        foreach (var (time, kind) in transitions)
        {
            if (kind == Transition.Wake && awakeSince == null)
                awakeSince = time;
            else if (kind == Transition.Sleep && awakeSince != null)
            {
                awake.Add((awakeSince.Value, time));
                awakeSince = null;
            }
        }
        if (awakeSince != null)
            awake.Add((awakeSince.Value, null));

        var openEnd = DateTime.Now < date.AddDays(1) ? DateTime.Now : date.AddDays(1);
        return awake.Where(a => (a.End ?? openEnd) - a.Start >= MinAwake).ToList();
    }

    /// <summary>
    /// The longest idle gap starting between 11:00 and 14:00
    /// </summary>
    private static (DateTime Start, DateTime End)? FindLunchGap(DateTime date, List<(DateTime Start, DateTime End)> idleGaps) =>
        idleGaps
            .Where(g => g.Start >= date.AddHours(11) && g.Start <= date.AddHours(14) && g.End - g.Start >= MinLunchIdle)
            .OrderByDescending(g => g.End - g.Start)
            .Select(g => ((DateTime, DateTime)?)g)
            .FirstOrDefault();

    /// <summary>
    /// A long idle gap late in the day: left the office and continued later (e.g. at home)
    /// </summary>
    private static bool IsOffPeriod((DateTime Start, DateTime End) gap) =>
        gap.Start.TimeOfDay >= OffPeriodEarliestStart && gap.End - gap.Start >= MinOffPeriod;

    /// <summary>
    /// Lunch is logged from the idle start (rounded to 15 minutes) for the actual idle duration,
    /// but at least 30 and at most 60 minutes. Without a detected idle gap: 12:00-12:30.
    /// </summary>
    private List<Event> CreateLunchBreakEvents(DateTime date, (DateTime Start, DateTime End)? idle)
    {
        if (idle is not { } gap)
        {
            return
            [
                CreateEvent(date.AddHours(12), EventType.LunchBreakStart, "Lunch break begins (default time)"),
                CreateEvent(date.AddHours(12.5), EventType.LunchBreakEnd, "Lunch break ends")
            ];
        }

        var (originalStart, originalEnd) = gap;
        var lunchStart = date + TimeHelper.RoundNearest(TimeOnly.FromDateTime(originalStart), 15).ToTimeSpan();
        var actualMinutes = (int)Math.Ceiling((originalEnd - lunchStart).TotalMinutes / 15.0) * 15;
        var durationMinutes = Math.Clamp(actualMinutes, LunchBreak.MinMinutes, LunchBreak.MaxMinutes);

        var details = new Dictionary<string, string>
        {
            ["OriginalTime"] = originalStart.ToString(DateTimeFormat),
            ["IdleUntil"] = originalEnd.ToString(DateTimeFormat),
            ["DetectionMethod"] = "Standby gap",
            ["Duration"] = $"{durationMinutes} minutes"
        };

        return
        [
            CreateEvent(lunchStart, EventType.LunchBreakStart, "Lunch break begins (detected from standby)", details),
            CreateEvent(lunchStart.AddMinutes(durationMinutes), EventType.LunchBreakEnd, "Lunch break ends", new(details))
        ];
    }

    private Event CreateEvent(DateTime timestamp, EventType eventType, string description, Dictionary<string, string>? details = null) => new()
    {
        Source = Name,
        Timestamp = timestamp,
        EventType = eventType,
        Description = description,
        Details = details ?? EventDetails.None
    };
}

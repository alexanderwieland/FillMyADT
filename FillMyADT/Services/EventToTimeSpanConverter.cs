using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using FillMyADT.Services.TimeSlots;
using Serilog;

namespace FillMyADT.Services;

/// <summary>
/// Converts a day's events into time slots:
/// 1. Holiday / Zeitausgleich days become a single whole-day slot.
/// 2. Boot and shutdown (Windows) define the working hours, starting with a short startup slot.
/// 3. Meetings, browser ticket blocks and the lunch break are fixed blocks (<see cref="FixedBlockPlanner"/>).
/// 4. The gaps between them are filled with Git work slots (<see cref="WorkSlotBuilder"/>).
/// 5. Same-ticket work is merged, off periods are cut out and the location is applied.
/// </summary>
public class EventToTimeSpanConverter
{
    private static readonly ILogger Log = Serilog.Log.ForContext<EventToTimeSpanConverter>();

    private const int StartupRoundingMinutes = 5;
    private const int ShutdownRoundingMinutes = 5;
    private const int QuarterHour = 15;
    // A meeting starting at most this long after the shutdown still extends the work end
    private const int MeetingAfterShutdownMinutes = 15;
    private static readonly TimeOnly LatestWorkEnd = new(22, 0);

    private readonly EventSourceRegistry? _registry;
    private readonly ConfigurationService? _configurationService;

    private AppConfiguration? _appConfig => _configurationService?.Current;

    public EventToTimeSpanConverter(EventSourceRegistry? registry = null, ConfigurationService? configurationService = null)
    {
        _registry = registry;
        _configurationService = configurationService;
    }

    public async Task<IReadOnlyList<TimeSlot>> ConvertEventsToTimeSlotsAsync(IReadOnlyList<Event> events, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(events);

        if (events.Count == 0)
            return [];

        var branches = await BranchTimeline.BuildAsync(events, _registry?.Git.BranchLookup, cancellationToken);
        return ConvertDay(events.OrderBy(e => e.Timestamp).ToList(), branches);
    }

    private IReadOnlyList<TimeSlot> ConvertDay(List<Event> events, BranchTimeline branches)
    {
        var specialEvent = events.FirstOrDefault(e => e.EventType is EventType.SpecialWholeDayHoliday or EventType.SpecialWholeDayZeitausgleich);
        if (specialEvent != null)
            return [CreateWholeDaySlot(specialEvent)];

        var bootEvent = events.FirstOrDefault(e => e.EventType == EventType.Boot);
        if (bootEvent == null)
        {
            Log.Warning("No Boot event found, cannot create time slots");
            return [];
        }

        var date = DateOnly.FromDateTime(bootEvent.Timestamp);
        var dayEvents = GetEventsOfDay(events, date);
        var (offPeriods, finalShutdown) = FindOffPeriods(dayEvents, bootEvent);

        var startupSlot = CreateStartupSlot(date, bootEvent);
        var workStart = startupSlot.EndTime;
        var workEnd = GetWorkEnd(date, finalShutdown);
        var cutPeriods = offPeriods;
        if (finalShutdown != null)
        {
            (workEnd, var idleGap) = ExtendWorkEnd(dayEvents, finalShutdown, workEnd);
            if (idleGap != null)
                cutPeriods = [.. offPeriods, idleGap.Value];
        }
        var workEvents = dayEvents
            .Where(IsWorkEvent)
            .Where(e => TimeOnly.FromDateTime(e.Timestamp) >= workStart && TimeOnly.FromDateTime(e.Timestamp) <= workEnd)
            .ToList();

        var fixedBlocks = FixedBlockPlanner.Plan(dayEvents, workEvents, workStart, workEnd);
        var timeSlots = new List<TimeSlot> { startupSlot };
        timeSlots.AddRange(FillWorkingHours(date, workStart, workEnd, fixedBlocks, new WorkSlotBuilder(date, workEvents, branches)));

        timeSlots = TimeSlotPostProcessor.MergeConsecutiveSameTicketSlots(timeSlots);
        timeSlots = TimeSlotPostProcessor.RemoveOffPeriods(timeSlots, cutPeriods);
        ApplyLocation(timeSlots, isHomeofficeDay: events.Any(e => e.EventType == EventType.SpecialWholeDayHomeoffice), offPeriods);

        Log.Information("Converted {EventCount} events into {SlotCount} time slots", events.Count, timeSlots.Count);
        return timeSlots;
    }

    /// <summary>
    /// Events of this day only, since times are compared as <see cref="TimeOnly"/> later.
    /// End events at/after midnight are kept to close blocks that run into the next day.
    /// </summary>
    private static List<Event> GetEventsOfDay(List<Event> events, DateOnly date) =>
        events.Where(e => DateOnly.FromDateTime(e.Timestamp) == date
                || (e.EventType is EventType.CalendarMeetingEnd or EventType.ReviewEnd or EventType.TicketEnd or EventType.TicketCreationEnd
                    && DateOnly.FromDateTime(e.Timestamp) == date.AddDays(1)))
            .ToList();

    /// <summary>
    /// A shutdown followed by a later boot is an off period; only a trailing shutdown ends the day
    /// </summary>
    private static (List<(TimeOnly Start, TimeOnly End)> OffPeriods, Event? FinalShutdown) FindOffPeriods(List<Event> dayEvents, Event bootEvent)
    {
        var offPeriods = new List<(TimeOnly Start, TimeOnly End)>();
        Event? shutdown = null;
        foreach (var e in dayEvents.Where(e => e.EventType is EventType.Boot or EventType.Shutdown && e.Timestamp > bootEvent.Timestamp))
        {
            if (e.EventType == EventType.Shutdown)
                shutdown = e;
            else if (shutdown != null)
            {
                offPeriods.Add((TimeHelper.RoundDown(TimeOnly.FromDateTime(shutdown.Timestamp), ShutdownRoundingMinutes),
                                TimeHelper.RoundUp(TimeOnly.FromDateTime(e.Timestamp), StartupRoundingMinutes)));
                shutdown = null;
            }
        }
        return (offPeriods, shutdown);
    }

    /// <summary>
    /// Startup slot: boot rounded up to 5 minutes until the next quarter hour (at least 15 minutes if that would be empty)
    /// </summary>
    private static TimeSlot CreateStartupSlot(DateOnly date, Event bootEvent)
    {
        var start = TimeHelper.RoundUp(TimeOnly.FromDateTime(bootEvent.Timestamp), StartupRoundingMinutes);
        var end = TimeHelper.RoundUp(start, QuarterHour);
        if (start == end)
            end = end.AddMinutes(QuarterHour);

        return new TimeSlot
        {
            Date = date,
            StartTime = start,
            EndTime = end,
            Text = "Startup",
            Category = TimeSlotCategory.Startup
        };
    }

    /// <summary>
    /// Shutdown rounded down to 5 minutes; without shutdown "now" while still running today, else 22:00
    /// </summary>
    private static TimeOnly GetWorkEnd(DateOnly date, Event? finalShutdown)
    {
        if (finalShutdown != null)
            return TimeHelper.RoundDown(TimeOnly.FromDateTime(finalShutdown.Timestamp), ShutdownRoundingMinutes);

        var now = TimeOnly.FromDateTime(DateTime.Now);
        return date == DateOnly.FromDateTime(DateTime.Today) && now < LatestWorkEnd
            ? TimeHelper.RoundDown(now, ShutdownRoundingMinutes)
            : LatestWorkEnd;
    }

    /// <summary>
    /// The Windows shutdown can be too early, since short wake-ups are ignored (e.g. standby during a meeting).<br/>
    /// A meeting running at the shutdown or starting shortly after it extends the day to its end.<br/>
    /// Git activity after that extends it too; the idle time before it is returned as a gap to cut out.
    /// </summary>
    private static (TimeOnly WorkEnd, (TimeOnly Start, TimeOnly End)? IdleGap) ExtendWorkEnd(List<Event> dayEvents, Event finalShutdown, TimeOnly workEnd)
    {
        var activeUntil = TimeOnly.FromDateTime(finalShutdown.Timestamp);
        var latestMeetingStart = finalShutdown.Timestamp.AddMinutes(MeetingAfterShutdownMinutes);

        var meetingEnd = dayEvents
            .Where(e => e.EventType == EventType.CalendarMeetingStart && e.Timestamp <= latestMeetingStart)
            .Select(start => FixedBlockPlanner.FindEndEvent(start, dayEvents, []))
            .Where(end => end != null && end.Timestamp.Date == finalShutdown.Timestamp.Date)
            .Select(end => TimeOnly.FromDateTime(end!.Timestamp))
            .DefaultIfEmpty(workEnd)
            .Max();
        if (meetingEnd > workEnd)
            workEnd = activeUntil = meetingEnd;

        var lateGitTimes = dayEvents
            .Where(e => e.EventType is EventType.Commit or EventType.BranchSwitch)
            .Select(e => TimeOnly.FromDateTime(e.Timestamp))
            .Where(time => time > activeUntil && time < LatestWorkEnd)
            .ToList();
        if (lateGitTimes.Count == 0)
            return (workEnd, null);

        var lateStart = TimeHelper.RoundDown(lateGitTimes.Min(), ShutdownRoundingMinutes);
        var lateEnd = TimeHelper.RoundDown(lateGitTimes.Max(), ShutdownRoundingMinutes).AddMinutes(ShutdownRoundingMinutes);
        Log.Information("Git activity after the shutdown extends the work end from {WorkEnd} to {LateEnd}", workEnd, lateEnd);
        return (lateEnd, lateStart > workEnd ? (workEnd, lateStart) : null);
    }

    /// <summary>
    /// Events that fill gaps (commits, checkouts, ...) as opposed to boundaries and fixed blocks
    /// </summary>
    private static bool IsWorkEvent(Event e) => e.EventType is not (EventType.Boot or EventType.Shutdown
        or EventType.CalendarMeetingStart or EventType.CalendarMeetingEnd
        or EventType.TicketStart or EventType.TicketEnd
        or EventType.TicketCreationStart or EventType.TicketCreationEnd
        or EventType.ReviewStart or EventType.ReviewEnd
        or EventType.LunchBreakStart or EventType.LunchBreakEnd);

    /// <summary>
    /// Fixed blocks as slots, with work slots in every gap between them
    /// </summary>
    private static IEnumerable<TimeSlot> FillWorkingHours(DateOnly date, TimeOnly workStart, TimeOnly workEnd,
        List<FixedBlock> fixedBlocks, WorkSlotBuilder workSlots)
    {
        var currentTime = workStart;
        foreach (var block in fixedBlocks)
        {
            var blockStart = block.Start < currentTime ? currentTime : block.Start;
            if (blockStart >= block.End)
                continue;

            if (currentTime < blockStart)
            {
                foreach (var slot in workSlots.Fill(currentTime, blockStart))
                    yield return slot;
            }

            yield return new TimeSlot
            {
                Date = date,
                StartTime = blockStart,
                EndTime = block.End,
                Tickets = block.Tickets,
                Text = block.Subject,
                Category = block.Category,
                Details = block.Details
            };
            currentTime = block.End;
        }

        if (currentTime < workEnd)
        {
            foreach (var slot in workSlots.Fill(currentTime, workEnd))
                yield return slot;
        }
    }

    /// <summary>
    /// Home office days are HOME, otherwise the default location. After an off period
    /// (e.g. shut down in the office, started again in the evening) the user works from home.
    /// </summary>
    private void ApplyLocation(List<TimeSlot> timeSlots, bool isHomeofficeDay, List<(TimeOnly Start, TimeOnly End)> offPeriods)
    {
        var location = isHomeofficeDay ? Location.HOME : _appConfig?.DefaultLocation ?? Location.WV;
        var homeFrom = offPeriods.Count > 0 ? offPeriods[0].End : (TimeOnly?)null;

        foreach (var slot in timeSlots)
            slot.Location = homeFrom != null && slot.StartTime >= homeFrom ? Location.HOME : location;

        if (isHomeofficeDay)
            Log.Information("Applied Home location to all {SlotCount} time slots for Homeoffice day", timeSlots.Count);
    }

    /// <summary>
    /// Holiday: configurable work hours from 08:00 (default 6.4h = 6h 24min); Zeitausgleich: 00:00 - 00:00 (no hours)
    /// </summary>
    private TimeSlot CreateWholeDaySlot(Event specialEvent)
    {
        var category = TimeSlotCategoryExtensions.ParseEventType(specialEvent.EventType);
        var eightAm = new TimeOnly(8, 0);

        var (description, startTime, endTime) = category switch
        {
            TimeSlotCategory.Urlaub => ("Holiday", eightAm, eightAm.AddMinutes((int)((_appConfig?.WorkHours ?? 6.4) * 60))),
            TimeSlotCategory.Zeitausgleich => ("Zeitausgleich", TimeOnly.MinValue, TimeOnly.MinValue),
            _ => ("Special Day", eightAm, new TimeOnly(17, 0))
        };

        var slot = new TimeSlot
        {
            Date = DateOnly.FromDateTime(specialEvent.Timestamp),
            StartTime = startTime,
            EndTime = endTime,
            Text = specialEvent.Description ?? description,
            Category = category
        };

        Log.Information("Created special whole-day {Category} timeslot for {Date} ({Start} - {End})", category, slot.Date, startTime, endTime);
        return slot;
    }
}

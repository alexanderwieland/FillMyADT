using FillMyADT.Models;
using Serilog;

namespace FillMyADT.Services.TimeSlots;

/// <summary>
/// Final clean-up of a day's time slots: merge same-ticket work and cut out periods the machine was off
/// </summary>
internal static class TimeSlotPostProcessor
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(TimeSlotPostProcessor));

    /// <summary>
    /// Merge directly consecutive work/browser slots with the same ticket. Any other slot type
    /// (meeting, break, startup) breaks the chain. The merged slot keeps the Git slot's data and the longest text.
    /// </summary>
    public static List<TimeSlot> MergeConsecutiveSameTicketSlots(List<TimeSlot> timeSlots)
    {
        var result = new List<TimeSlot>(timeSlots.Count);
        var i = 0;

        while (i < timeSlots.Count)
        {
            var current = timeSlots[i];
            var runEnd = i + 1;
            if (IsMergeable(current) && !string.IsNullOrEmpty(current.TicketNr))
            {
                while (runEnd < timeSlots.Count && IsMergeable(timeSlots[runEnd]) && timeSlots[runEnd].TicketNr == current.TicketNr)
                    runEnd++;
            }

            result.Add(runEnd > i + 1 ? Merge(timeSlots[i..runEnd]) : current);
            i = runEnd;
        }

        return result;
    }

    private static bool IsMergeable(TimeSlot slot) =>
        slot.Category is TimeSlotCategory.Work or TimeSlotCategory.RedmineTickets or TimeSlotCategory.TfsWork;

    private static TimeSlot Merge(List<TimeSlot> run)
    {
        // Prefer the Git slot as the base so its Category, Source, Repository and Branch win
        var baseSlot = run.FirstOrDefault(s => s.Category == TimeSlotCategory.Work) ?? run[0];
        Log.Debug("Merged {Count} consecutive work slots with ticket {Ticket} into {Start}-{End}",
            run.Count, run[0].TicketNr, run[0].StartTime, run[^1].EndTime);

        return baseSlot with
        {
            StartTime = run[0].StartTime,
            EndTime = run[^1].EndTime,
            Text = run
                .Select(s => s.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t) && t != "Work")
                .OrderByDescending(t => t.Length)
                .FirstOrDefault() ?? "Work"
        };
    }

    /// <summary>
    /// Cut the periods where the machine was off out of the slots, splitting slots that span an off period
    /// </summary>
    public static List<TimeSlot> RemoveOffPeriods(List<TimeSlot> timeSlots, List<(TimeOnly Start, TimeOnly End)> offPeriods)
    {
        if (offPeriods.Count == 0)
            return timeSlots;

        var result = new List<TimeSlot>();
        foreach (var slot in timeSlots)
        {
            var pieces = new List<TimeSlot> { slot };
            foreach (var (offStart, offEnd) in offPeriods)
            {
                pieces = pieces.SelectMany(p => p.EndTime <= offStart || p.StartTime >= offEnd
                    ? [p]
                    : new[] { p with { EndTime = offStart }, p with { StartTime = offEnd } }
                        .Where(x => x.StartTime < x.EndTime)).ToList();
            }
            result.AddRange(pieces);
        }

        Log.Information("Removed {Count} off period(s) from time slots", offPeriods.Count);
        return result;
    }
}

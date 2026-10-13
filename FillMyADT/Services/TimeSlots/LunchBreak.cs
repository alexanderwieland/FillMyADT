using FillMyADT.Models;
using Serilog;

namespace FillMyADT.Services.TimeSlots;

/// <summary>
/// Lunch break rules: 30-60 minutes inside 11:30-14:00, never overlapping another fixed block
/// </summary>
internal static class LunchBreak
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(LunchBreak));

    public static readonly TimeOnly WindowStart = new(11, 30);
    public static readonly TimeOnly WindowEnd = new(14, 0);
    public const int MinMinutes = 30;
    public const int MaxMinutes = 60;
    private static readonly TimeOnly DefaultStart = new(11, 30);
    private static readonly TimeOnly DefaultEnd = new(12, 00);

    public static bool OverlapsWindow(TimeOnly start, TimeOnly end) => end > WindowStart && start < WindowEnd;

    /// <summary>
    /// Pick a lunch break when no source reported one: from gaps between meetings in the break window if there
    /// are any, otherwise from a gap between work events, otherwise the default.
    /// </summary>
    public static (TimeOnly Start, TimeOnly End) Detect(List<FixedBlock> blocks, List<Event> workEvents)
    {
        var blocksInWindow = blocks
            .Where(b => OverlapsWindow(b.Start, b.End))
            .OrderBy(b => b.Start)
            .ToList();

        var detected = blocksInWindow.Count > 0
            ? FindGapBetweenBlocks(blocksInWindow)
            : FindGapBetweenWorkEvents(workEvents);

        return detected ?? (DefaultStart, DefaultEnd);
    }

    /// <summary>
    /// Place the break at the free spot closest to its detected start inside the break window,
    /// keeping its duration when possible and shrinking to <see cref="MinMinutes"/> if needed. Returns null if none fits.
    /// </summary>
    public static FixedBlock? Fit(FixedBlock brk, List<FixedBlock> others)
    {
        var duration = (int)(brk.End - brk.Start).TotalMinutes;
        var gaps = FreeGapsInWindow(others);

        foreach (var minutes in new[] { Math.Max(MinMinutes, duration), MinMinutes }.Distinct())
        {
            var best = gaps
                .Where(g => (g.End - g.Start).TotalMinutes >= minutes)
                .Select(g => Clamp(brk.Start, g.Start, g.End.AddMinutes(-minutes)))
                .OrderBy(start => Math.Abs((start - brk.Start).TotalMinutes))
                .Select(start => (TimeOnly?)start)
                .FirstOrDefault();

            if (best is { } start)
            {
                if (start != brk.Start || minutes != duration)
                    Log.Debug("Break moved from {OldStart} to {NewStart} ({Minutes} min) to avoid overlaps", brk.Start, start, minutes);
                return brk with { Start = start, End = start.AddMinutes(minutes) };
            }
        }

        Log.Warning("No free {Minutes}-minute gap for the break between {From} and {To}; omitting the detected break at {Start}",
            MinMinutes, WindowStart, WindowEnd, brk.Start);
        return null;
    }

    private static List<(TimeOnly Start, TimeOnly End)> FreeGapsInWindow(List<FixedBlock> blocks)
    {
        var gaps = new List<(TimeOnly Start, TimeOnly End)>();
        var cursor = WindowStart;
        foreach (var block in blocks.Where(b => OverlapsWindow(b.Start, b.End)).OrderBy(b => b.Start))
        {
            if (block.Start > cursor)
                gaps.Add((cursor, block.Start));
            if (block.End > cursor)
                cursor = block.End;
        }
        if (cursor < WindowEnd)
            gaps.Add((cursor, WindowEnd));
        return gaps;
    }

    private static TimeOnly Clamp(TimeOnly value, TimeOnly min, TimeOnly max) => value < min ? min : value > max ? max : value;

    /// <summary>
    /// A break-sized gap between commits/work events inside the break window
    /// </summary>
    private static (TimeOnly Start, TimeOnly End)? FindGapBetweenWorkEvents(List<Event> workEvents)
    {
        var times = workEvents
            .Select(e => TimeOnly.FromDateTime(e.Timestamp))
            .Where(t => t >= WindowStart && t <= WindowEnd)
            .Order()
            .ToList();

        for (var i = 0; i < times.Count - 1; i++)
        {
            if (IsBreakSized(times[i], times[i + 1]))
                return (times[i], times[i].AddMinutes(MinMinutes));
        }

        return null;
    }

    /// <summary>
    /// A break-sized gap inside the break window between, before or after blocks
    /// </summary>
    private static (TimeOnly Start, TimeOnly End)? FindGapBetweenBlocks(List<FixedBlock> blocksInWindow)
    {
        var gaps = new List<(TimeOnly Start, TimeOnly End)>();
        for (var i = 0; i < blocksInWindow.Count - 1; i++)
            gaps.Add((blocksInWindow[i].End, blocksInWindow[i + 1].Start));
        gaps.Add((WindowStart, blocksInWindow[0].Start));
        gaps.Add((blocksInWindow[^1].End, WindowEnd));

        foreach (var (rawStart, rawEnd) in gaps)
        {
            var start = rawStart < WindowStart ? WindowStart : rawStart;
            var end = rawEnd > WindowEnd ? WindowEnd : rawEnd;
            if (IsBreakSized(start, end))
            {
                Log.Information("Detected lunch break from meeting gap: {Start} - {End}", start, start.AddMinutes(MinMinutes));
                return (start, start.AddMinutes(MinMinutes));
            }
        }

        return null;
    }

    private static bool IsBreakSized(TimeOnly start, TimeOnly end) =>
        end > start && (end - start).TotalMinutes is >= MinMinutes and <= MaxMinutes;
}

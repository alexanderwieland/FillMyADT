using FillMyADT.Helper;
using FillMyADT.Models;
using System.Text;

namespace FillMyADT.Services;

/// <summary>
/// Formats events and time slots for clipboard export
/// </summary>
public class ClipboardFormatterService
{
    public string FormatEvents(IReadOnlyList<Event> events, DateTime date)
    {
        ArgumentNullException.ThrowIfNull(events);

        var sb = new StringBuilder();
        sb.AppendLine($"=== Events for {date:yyyy-MM-dd} ===");
        sb.AppendLine($"Total: {events.Count} events");
        sb.AppendLine();

        foreach (var evt in events)
        {
            sb.AppendLine($"{evt.Timestamp:HH:mm:ss} - {evt.EventType}");
            sb.AppendLine($"  Source: {evt.Source}");

            if (!string.IsNullOrEmpty(evt.Description))
                sb.AppendLine($"  Description: {evt.Description}");

            AppendInfo(sb, "  ", TicketParser.Format(evt.Tickets), evt.Repository, evt.Branch, evt.Details);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    public string FormatTimeSlots(IReadOnlyList<TimeSlot> timeSlots, DateTime date)
    {
        ArgumentNullException.ThrowIfNull(timeSlots);

        var sb = new StringBuilder();
        sb.AppendLine($"=== Time Slots for {date:yyyy-MM-dd} ===");

        var totalDuration = TimeSpan.FromMinutes(timeSlots.Sum(s => s.Duration.TotalMinutes));
        sb.AppendLine($"Total: {timeSlots.Count} slots, {TimeHelper.FormatDuration(totalDuration)}");
        sb.AppendLine();

        foreach (var slot in timeSlots)
        {
            sb.Append($"{slot.StartTime:HH:mm} - {slot.EndTime:HH:mm} ({TimeHelper.FormatDuration(slot.Duration)})");
            if (!string.IsNullOrEmpty(slot.TicketNr))
                sb.Append($" [{slot.TicketNr}]");
            sb.Append($" [{slot.Source}]");
            sb.AppendLine();

            sb.AppendLine($"  {slot.Text}");

            sb.AppendLine($"  📍 {slot.Location}");

            AppendInfo(sb, "  ", tickets: null, slot.Repository, slot.Branch, slot.Details);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void AppendInfo(StringBuilder sb, string indent, string? tickets, string? repository, string? branch,
        IReadOnlyDictionary<string, string> details)
    {
        if (tickets != null)
            sb.AppendLine($"{indent}Tickets: {tickets}");
        if (repository != null)
            sb.AppendLine($"{indent}Repository: {repository}");
        if (branch != null)
            sb.AppendLine($"{indent}Branch: {branch}");
        foreach (var (key, value) in details)
            sb.AppendLine($"{indent}{key}: {value}");
    }
}

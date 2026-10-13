using FillMyADT.Models;

namespace FillMyADT.Services.TimeSlots;

/// <summary>
/// Manual merge of two time slots chosen by the user in the export preview
/// </summary>
public static class TimeSlotMerge
{
    /// <summary>
    /// Replace <paramref name="first"/> and the later <paramref name="second"/> slot by one slot from the start of the
    /// first to the end of the second. Text and ticket come from the first slot, else from the second.
    /// Returns the unchanged list if either slot is not part of it.
    /// </summary>
    public static IReadOnlyList<TimeSlot> Merge(IReadOnlyList<TimeSlot> slots, TimeSlot first, TimeSlot second)
    {
        var result = slots.ToList();
        var firstIndex = result.IndexOf(first);
        var secondIndex = result.IndexOf(second);
        if (firstIndex < 0 || secondIndex < 0)
            return slots;

        var merged = first with
        {
            EndTime = second.EndTime,
            Text = string.IsNullOrEmpty(first.Text) ? second.Text : first.Text,
            Tickets = first.Tickets.Count == 0 ? second.Tickets : first.Tickets
        };

        result.RemoveAt(Math.Max(firstIndex, secondIndex));
        result.RemoveAt(Math.Min(firstIndex, secondIndex));
        result.Insert(Math.Min(firstIndex, secondIndex), merged);
        return result;
    }
}

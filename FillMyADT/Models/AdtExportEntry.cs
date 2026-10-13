namespace FillMyADT.Models;

/// <summary>
/// Represents a single ADT export entry with all mapped fields
/// </summary>
public record AdtExportEntry
{
    /// <summary>
    /// Original time slot being exported
    /// </summary>
    public required TimeSlot TimeSlot { get; init; }

    /// <summary>
    /// BA - Bearbeiter (initials)
    /// </summary>
    public required string BA { get; init; }

    /// <summary>
    /// Datum - Date
    /// </summary>
    public required DateTime Datum { get; init; }

    /// <summary>
    /// Beginn - Start time
    /// </summary>
    public TimeOnly Beginn => TimeSlot.StartTime;

    /// <summary>
    /// Ende - End time
    /// </summary>
    public TimeOnly Ende => TimeSlot.EndTime;

    /// <summary>
    /// Dauer - Duration in hours (decimal)
    /// </summary>
    public double Dauer => TimeSlot.Duration.TotalHours;

    /// <summary>
    /// Ort - Location code
    /// </summary>
    public required Location Ort { get; init; }

    /// <summary>
    /// Betrieb - Company/Operation
    /// </summary>
    public required string Betrieb { get; init; }

    /// <summary>
    /// Projekt - Project code
    /// </summary>
    public required string Projekt { get; init; }

    /// <summary>
    /// The ticket if the project is a ticket number ("#12345"), else empty
    /// </summary>
    public IReadOnlyList<string> ProjektTickets => Projekt.StartsWith('#') ? [Projekt[1..]] : [];

    /// <summary>
    /// Dokumentation - Documentation text
    /// </summary>
    public required string Dokumentation { get; init; }

    /// <summary>
    /// Bereich - Area/Department
    /// </summary>
    public required string Bereich { get; init; }

    /// <summary>
    /// Formatted duration for display (e.g., "2.50h")
    /// </summary>
    public string FormattedDauer => $"{Dauer:F2}h";
}

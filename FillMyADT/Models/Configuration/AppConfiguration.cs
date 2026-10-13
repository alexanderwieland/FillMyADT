namespace FillMyADT.Models.Configuration;

/// <summary>
/// Root application configuration
/// </summary>
public class AppConfiguration
{
    /// <summary>
    /// User initials for event names and the ADT export (e.g., "apw")
    /// </summary>
    public string Initials { get; set; } = "apw";

    /// <summary>
    /// Default work hours for holiday/vacation days (e.g., 6.4 for 6 hours 24 minutes)
    /// </summary>
    public double WorkHours { get; set; } = 6.4;

    /// <summary>
    /// Default location for time slots when not in home office
    /// </summary>
    public Location DefaultLocation { get; set; } = Location.WV;

    public WindowsEventSourceConfig Windows { get; set; } = new();

    public GitEventSourceConfig Git { get; set; } = new() { ScanDirectory = @"C:\Work\Sync\Git\" };

    public OutlookEventSourceConfig Outlook { get; set; } = new();

    public EdgeEventSourceConfig Edge { get; set; } = new();
}

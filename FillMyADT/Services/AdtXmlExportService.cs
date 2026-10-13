using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using FillMyADT.Services.BrowserHistory;
using Serilog;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace FillMyADT.Services;

/// <summary>
/// Service for exporting time slots to ADT XML format
/// </summary>
public class AdtXmlExportService
{
    private static readonly ILogger Log = Serilog.Log.ForContext<AdtXmlExportService>();

    private readonly ConfigurationService _configurationService;
    private readonly TicketTitleService? _ticketTitles;

    private AppConfiguration _appConfig => _configurationService.Current;

    public AdtXmlExportService(ConfigurationService configurationService, TicketTitleService? ticketTitles = null)
    {
        ArgumentNullException.ThrowIfNull(configurationService);
        _configurationService = configurationService;
        _ticketTitles = ticketTitles;
    }

    /// <summary>
    /// Get export preview without writing to file (breaks are skipped)
    /// </summary>
    public IReadOnlyList<AdtExportEntry> GetExportPreview(IReadOnlyList<TimeSlot> timeSlots, DateTime date)
    {
        ArgumentNullException.ThrowIfNull(timeSlots);

        var resolvedBetriebeByTicket = ResolveBetriebeByTicket(timeSlots);
        return timeSlots
            .Where(slot => slot.Category != TimeSlotCategory.Break)
            .Select(slot => new AdtExportEntry
            {
                TimeSlot = slot,
                BA = _appConfig.Initials,
                Datum = date,
                Ort = GetOrt(slot),
                Betrieb = GetBetrieb(slot, resolvedBetriebeByTicket),
                Projekt = GetProjekt(slot),
                Dokumentation = GetDokumentation(slot),
                Bereich = "DEV"
            })
            .ToList();
    }

    /// <summary>
    /// Export time slots to ADT XML format, e.g. %LocalAppData%\ADT08\data\doku_apw_27_03_2026.xml
    /// </summary>
    public async Task<string> ExportToXmlAsync(IReadOnlyList<TimeSlot> timeSlots, DateTime date, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(timeSlots);

        var exportDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ADT08", "data");
        Directory.CreateDirectory(exportDirectory);
        var filePath = Path.Combine(exportDirectory, $"doku_{_appConfig.Initials}_{date:dd_MM_yyyy}.xml");

        var xml = CreateAdtXml(timeSlots, date);

        // Save to file (XDocument.ToString() would drop the XML declaration)
        await using (var stream = File.Create(filePath))
        {
            await xml.SaveAsync(stream, SaveOptions.None, cancellationToken);
        }

        Log.Information("Exported {Count} entries to ADT XML: {FilePath}", xml.Root!.Elements().Count(), filePath);
        return filePath;
    }

    /// <summary>
    /// Create ADT XML document from time slots (breaks are skipped)
    /// </summary>
    public XDocument CreateAdtXml(IReadOnlyList<TimeSlot> timeSlots, DateTime date)
    {
        ArgumentNullException.ThrowIfNull(timeSlots);

        return new XDocument(
            new XDeclaration("1.0", "utf-8", "yes"),
            new XElement("NewDataSet", GetExportPreview(timeSlots, date).Select(CreateAdoffenElement)));
    }

    private static XElement CreateAdoffenElement(AdtExportEntry entry)
    {
        var duration = entry.Dauer.ToString("F2", CultureInfo.InvariantCulture);

        return new XElement("ADoffen",
            new XElement("BA", entry.BA),
            new XElement("Datum", entry.Datum.ToString("yyyy-MM-ddTHH:mm:sszzz")),
            new XElement("Beginn", entry.Beginn.ToString("HH:mm")),
            new XElement("Ende", entry.Ende.ToString("HH:mm")),
            new XElement("Dauer", duration),
            new XElement("DauerWV", duration),
            new XElement("Ort", entry.Ort),
            new XElement("Betrieb", entry.Betrieb),
            new XElement("Projekt", entry.Projekt),
            new XElement("Dokumentation", entry.Dokumentation),
            new XElement("Bereich", entry.Bereich));
    }

    #region Field Mapping Logic

    /// <summary>
    /// Location code (Ort); absences are ABW (Abwesenheit)
    /// </summary>
    private static Location GetOrt(TimeSlot slot) =>
        slot.Category is TimeSlotCategory.Urlaub or TimeSlotCategory.Zeitausgleich ? Location.ABW : slot.Location;

    /// <summary>
    /// Betrieb recognized for a ticket somewhere in the day, so other slots of the same ticket get it too
    /// </summary>
    private Dictionary<string, string> ResolveBetriebeByTicket(IReadOnlyList<TimeSlot> timeSlots)
    {
        var resolved = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var slot in timeSlots.Where(slot => IsTicketWorkCategory(slot.Category)))
        {
            // Cockpit (MIW) is not passed on: it describes the work, not the ticket
            if (GetRecognizedBetrieb(GetSearchText(slot)) is { } betrieb and not "MIW")
            {
                foreach (var ticket in slot.Tickets)
                    resolved.TryAdd(ticket, betrieb);
            }
        }

        return resolved;
    }

    private static bool IsTicketWorkCategory(TimeSlotCategory category) =>
        category is TimeSlotCategory.RedmineTickets or TimeSlotCategory.TfsWork or TimeSlotCategory.Work or TimeSlotCategory.TicketCreation;

    private static bool IsMeetingWith(TimeSlot slot, string keyword) =>
        slot.Category == TimeSlotCategory.Meeting && slot.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Everything known about the work, searched for Betrieb keywords: slot text, Git repository and branch,
    /// the source details (Redmine/TFS URLs and page titles, e.g. ".../_git/MP2.Gast/...") and the ticket titles
    /// </summary>
    private string GetSearchText(TimeSlot slot) =>
        string.Join(" ", new[] { slot.Text, slot.Repository, slot.Branch }
            .Concat(slot.Details.Values)
            .Concat(slot.Tickets.Select(ticket => _ticketTitles?.GetTitle(ticket)))
            .Where(value => !string.IsNullOrEmpty(value)));

    /// <summary>
    /// Betrieb from keywords, in priority order: customer (NUHR, BD2), Cockpit (MIW), product (INFT, INFG); null if none
    /// </summary>
    private static string? GetRecognizedBetrieb(string text)
    {
        bool ContainsAny(params string[] keywords) => keywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase));

        return NuhrPattern.IsMatch(text) ? "NUHR"
            : Bd2Pattern.IsMatch(text) ? "BD2"
            : ContainsAny("cockpit") ? "MIW"
            : ContainsAny("info.therapy", "infomed.therapy", "MP2.Therapy") ? "INFT"
            : ContainsAny("info.gast", "infomed.gast", "MP2.Gast") ? "INFG"
            : null;
    }

    // Customer names as whole words, so e.g. hashes in URLs ("…3bd2f…") don't match
    private static readonly Regex NuhrPattern = new(@"(?<![a-z0-9])nuhr(?![a-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex Bd2Pattern = new(@"(?<![a-z0-9])bd2(?![a-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Company/operation (Betrieb)
    /// </summary>
    private string GetBetrieb(TimeSlot slot, IReadOnlyDictionary<string, string> resolvedBetriebeByTicket)
    {
        if (GetOrt(slot) == Location.ABW || slot.Category == TimeSlotCategory.Startup)
            return "MP2";

        // Ticket management is always booked on the fixed ticket #23755, which belongs to INFG
        if (slot.Category == TimeSlotCategory.RedmineTickets)
            return "INFG";

        if (IsTicketWorkCategory(slot.Category))
        {
            return GetRecognizedBetrieb(GetSearchText(slot))
                ?? slot.Tickets.Select(t => resolvedBetriebeByTicket.GetValueOrDefault(t)).FirstOrDefault(b => b != null)
                ?? "MIW";
        }

        return slot switch
        {
            _ when IsMeetingWith(slot, "nuhr") => "NUHR",
            _ when IsMeetingWith(slot, "bd2") => "BD2",
            { Category: TimeSlotCategory.Meeting } => "MP2",
            _ => "MIW"
        };
    }

    /// <summary>
    /// Project code (Projekt); several tickets can't be booked on one project
    /// </summary>
    private static string GetProjekt(TimeSlot slot) => slot switch
    {
        { Category: TimeSlotCategory.Urlaub } => "04-ABW-Urlaub",
        { Category: TimeSlotCategory.Zeitausgleich } => "04-ABW-Zeitausgleich",
        { Category: TimeSlotCategory.Startup } => "02-ORGA-Divers",
        _ when IsMeetingWith(slot, "nuhr") => "#37004",
        _ when IsMeetingWith(slot, "bd2") => "#41701",
        { Category: TimeSlotCategory.Meeting } => "01-DEV-interneAbstimmungen",
        { Category: TimeSlotCategory.RedmineTickets } => "#23755",
        { Tickets: [var ticket] } => $"#{ticket}",
        { Category: TimeSlotCategory.Work } or { Tickets.Count: > 0 } => "MIMWART",
        _ => "02-ORGA-Divers"
    };

    /// <summary>
    /// Documentation text (Dokumentation), slot text truncated to 100 characters by default
    /// </summary>
    private static string GetDokumentation(TimeSlot slot) => slot switch
    {
        { Category: TimeSlotCategory.Urlaub } => "Urlaub",
        { Category: TimeSlotCategory.Zeitausgleich } => "ZA",
        { Category: TimeSlotCategory.Startup } => "",
        { Category: TimeSlotCategory.Work, Tickets.Count: > 0 } => "Umsetzung",
        { Category: TimeSlotCategory.TfsWork, Tickets.Count: > 0 } => "Review",
        { Category: TimeSlotCategory.RedmineTickets, TicketNr: { } tickets } => $"Ticketmanagement {tickets}",
        { Category: TimeSlotCategory.RedmineTickets } => "Ticketmanagement",
        _ => slot.Text.Length > 100 ? slot.Text[..100] : slot.Text
    };

    #endregion
}

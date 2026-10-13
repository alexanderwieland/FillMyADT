using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Services;
using FillMyADT.Services.BrowserHistory;
using static FillMyADT.Tests.DayBuilder;

namespace FillMyADT.Tests;

public class AdtXmlExportServiceTests
{
    private static readonly DateOnly Monday = new(2026, 10, 5);
    private static readonly DateTime MondayDate = Monday.ToDateTime(TimeOnly.MinValue);

    private static TimeSlot Slot(string start, string end, TimeSlotCategory category, string text = "Work", string? ticket = null, Location location = Location.WV, Dictionary<string, string>? details = null, string? repository = null) => new()
    {
        Date = Monday,
        StartTime = Time(start),
        EndTime = Time(end),
        Category = category,
        Text = text,
        Tickets = TicketParser.Normalize(ticket?.Split(',')),
        Location = location,
        Details = details ?? EventDetails.None,
        Repository = repository
    };

    private static AdtXmlExportService CreateService() => new(AdtPipeline.CreateConfiguration());

    private static AdtExportEntry ExportSingle(TimeSlot slot) => CreateService().GetExportPreview([slot], MondayDate).Single();

    [Fact]
    public void WhenSlotIsBreakThenItIsNotExported()
    {
        Assert.Empty(CreateService().GetExportPreview([Slot("12:00", "12:30", TimeSlotCategory.Break, "Lunch Break")], MondayDate));
    }

    [Theory]
    [InlineData(TimeSlotCategory.Work, "12345", "MIW #12345 | Umsetzung")]
    [InlineData(TimeSlotCategory.Work, null, "MIW MIMWART | Work")]
    [InlineData(TimeSlotCategory.Work, "12345, 67890", "MIW MIMWART | Umsetzung")]
    [InlineData(TimeSlotCategory.TfsWork, "42881, 42882", "MIW MIMWART | Review")]
    [InlineData(TimeSlotCategory.TfsWork, "42881", "MIW #42881 | Review")]
    [InlineData(TimeSlotCategory.RedmineTickets, "23001", "INFG #23755 | Ticketmanagement #23001")]
    [InlineData(TimeSlotCategory.Meeting, null, "MP2 01-DEV-interneAbstimmungen | Work")]
    [InlineData(TimeSlotCategory.Startup, null, "MP2 02-ORGA-Divers | ")]
    [InlineData(TimeSlotCategory.Urlaub, null, "MP2 04-ABW-Urlaub | Urlaub")]
    [InlineData(TimeSlotCategory.Zeitausgleich, null, "MP2 04-ABW-Zeitausgleich | ZA")]
    public void WhenCategoryIsMappedThenBetriebProjektAndDokumentationMatch(TimeSlotCategory category, string? ticket, string expected)
    {
        var entry = ExportSingle(Slot("08:00", "09:00", category, ticket: ticket));

        Assert.Equal(expected, $"{entry.Betrieb} {entry.Projekt} | {entry.Dokumentation}");
    }

    /// <summary>
    /// Keyword order for work slots: customer (NUHR, BD2), then Cockpit (MIW), then product (INFT, INFG), else MIW.
    /// The keywords may come from the slot text, the Git repository, or the browser page title / URL.
    /// </summary>
    [Theory]
    // Product from the different places
    [InlineData(TimeSlotCategory.Work, "Repository", "info.gast", "INFG")]
    [InlineData(TimeSlotCategory.Work, "Repository", "infomed.gast", "INFG")]
    [InlineData(TimeSlotCategory.Work, "Repository", "MP2.Gast", "INFG")]
    [InlineData(TimeSlotCategory.Work, "Repository", "info.therapy", "INFT")]
    [InlineData(TimeSlotCategory.Work, "Repository", "infomed.therapy", "INFT")]
    [InlineData(TimeSlotCategory.Work, "Repository", "MP2.Therapy", "INFT")]
    [InlineData(TimeSlotCategory.TicketCreation, "Url", "https://redmine.test/issues/123?project=infomed.gast", "INFG")]
    [InlineData(TimeSlotCategory.TfsWork, "PageTitle", "MP2.Gast project", "INFG")]
    [InlineData(TimeSlotCategory.TfsWork, "PageTitle", "infomed.therapy update", "INFT")]
    [InlineData(TimeSlotCategory.Work, "Repository", "UnrelatedProject", "MIW")]
    // Cockpit beats the product
    [InlineData(TimeSlotCategory.Work, "Text", "Cockpit implementation", "MIW")]
    [InlineData(TimeSlotCategory.TicketCreation, "Text", "Cockpit implementation", "MIW")]
    [InlineData(TimeSlotCategory.TfsWork, "PageTitle", "MP2 Cockpit - infomed.Gast", "MIW")]
    // Customer beats everything
    [InlineData(TimeSlotCategory.TfsWork, "PageTitle", "Feature/Change #37259: infomed.Gast - Vorlagen - Nuhr - Einführung - Projektplattform", "NUHR")]
    [InlineData(TimeSlotCategory.TfsWork, "PageTitle", "User-Story #41581: (NUHR Themen) Gast - Projektplattform", "NUHR")]
    [InlineData(TimeSlotCategory.TfsWork, "PageTitle", "Support #40000: BD2 - info.Therapy Export - Projektplattform", "BD2")]
    [InlineData(TimeSlotCategory.TfsWork, "PageTitle", "MP2 Cockpit - Nuhr", "NUHR")]
    // Customer names only as whole words
    [InlineData(TimeSlotCategory.TfsWork, "PageTitle", "Nuhrberg Gasthof", "MIW")]
    [InlineData(TimeSlotCategory.TfsWork, "Url", "https://tfs.mp2.at/x?id=3bd2f9", "MIW")]
    public void BetriebFollowsKeywordOrder(TimeSlotCategory category, string field, string value, string expected)
    {
        var slot = field switch
        {
            "Text" => Slot("08:00", "09:00", category, text: value, ticket: "123"),
            "Repository" => Slot("08:00", "09:00", category, repository: value),
            "PageTitle" => Slot("08:00", "09:00", category, ticket: "123", details: new() { ["PageTitle"] = value }),
            "Url" => Slot("08:00", "09:00", category, ticket: "123", details: new() { ["Url1"] = value }),
            _ => throw new ArgumentOutOfRangeException(nameof(field))
        };

        Assert.Equal(expected, ExportSingle(slot).Betrieb);
    }

    [Theory]
    [InlineData(true, "NUHR")]
    [InlineData(false, "MIW")]
    public void WhenTicketTitleIsKnownThenBetriebUsesIt(bool titleKnown, string expected)
    {
        var configuration = AdtPipeline.CreateConfiguration();
        var titles = new TicketTitleService(configuration);
        if (titleKnown)
            titles.SetTitles(new Dictionary<string, string> { ["37259"] = "infomed.Gast - Vorlagen - Nuhr - Einführung" });

        var entry = new AdtXmlExportService(configuration, titles)
            .GetExportPreview([Slot("08:00", "09:00", TimeSlotCategory.Work, text: "Added Template uniqueness", ticket: "37259")], MondayDate)
            .Single();

        Assert.Equal(expected, entry.Betrieb);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WhenAnotherSlotResolvesTicketBetriebThenMiwFallbackReusesIt(bool recognizedSlotFirst)
    {
        var unrecognizedSlot = Slot("08:00", "09:00", TimeSlotCategory.Work, ticket: "12345");
        var recognizedSlot = Slot("09:00", "10:00", TimeSlotCategory.Work, ticket: "12345", repository: "infomed.gast");
        TimeSlot[] slots = recognizedSlotFirst ? [recognizedSlot, unrecognizedSlot] : [unrecognizedSlot, recognizedSlot];

        var entries = CreateService().GetExportPreview(slots, MondayDate);

        Assert.Equal(["INFG", "INFG"], entries.Select(entry => entry.Betrieb));
    }

    [Fact]
    public async Task WhenCommitRepositoryIdentifiesProductThenExportedWorkUsesIt()
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Commit("09:00", "Implement feature", repository: "infomed.therapy")
            .Shutdown("10:00");

        var entry = Assert.Single(await AdtPipeline.ExportAsync(day), item => item.TimeSlot.Category == TimeSlotCategory.Work);

        Assert.Equal("INFT", entry.Betrieb);
        Assert.Equal("infomed.therapy", entry.TimeSlot.Repository);
    }

    [Theory]
    [InlineData(TimeSlotCategory.Urlaub, Location.WV, Location.ABW)]
    [InlineData(TimeSlotCategory.Zeitausgleich, Location.HOME, Location.ABW)]
    [InlineData(TimeSlotCategory.Work, Location.HOME, Location.HOME)]
    [InlineData(TimeSlotCategory.Meeting, Location.WV, Location.WV)]
    public void WhenSlotHasLocationThenOrtIsMapped(TimeSlotCategory category, Location location, Location expected)
    {
        Assert.Equal(expected, ExportSingle(Slot("08:00", "09:00", category, location: location)).Ort);
    }

    [Fact]
    public void WhenExportedToXmlThenRowContainsAllAdtFields()
    {
        var xml = CreateService().CreateAdtXml([Slot("08:00", "09:45", TimeSlotCategory.Work, ticket: "12345")], MondayDate);

        var row = xml.Root!.Element("ADoffen")!;
        var fields = row.Elements().Where(e => e.Name != "Datum").Select(e => $"{e.Name}={e.Value}");

        Assert.Equal(
        [
            "BA=apw", "Beginn=08:00", "Ende=09:45", "Dauer=1.75", "DauerWV=1.75", "Ort=WV",
            "Betrieb=MIW", "Projekt=#12345", "Dokumentation=Umsetzung", "Bereich=DEV",
        ], fields);
    }

    [Fact]
    public void WhenExportedToXmlThenDatumIsTheExportDate()
    {
        var xml = CreateService().CreateAdtXml([Slot("08:00", "09:00", TimeSlotCategory.Work)], MondayDate);

        var datum = DateTimeOffset.Parse(xml.Root!.Element("ADoffen")!.Element("Datum")!.Value, System.Globalization.CultureInfo.InvariantCulture);

        Assert.Equal(new DateTime(2026, 10, 5), datum.DateTime);
    }
}

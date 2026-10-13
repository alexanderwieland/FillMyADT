using System.Globalization;
using System.IO;
using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using FillMyADT.Services;
using FillMyADT.Services.EventSources;
using Microsoft.Data.Sqlite;

namespace FillMyADT.Tests;

public sealed class EdgeEventSourceTests : IDisposable
{
    private static readonly DateTime Day = new(2026, 10, 15);
    private const string FormUrl = "https://redmine.mp2.at/projects/infomed-gast/issues/new";
    private const string FormTitle = "Neues Ticket - info.Gast - Projektplattform";
    private const string CreationText = "Ticketerstellung und Beschreibung";
    private readonly string _profile = Path.Combine(Path.GetTempPath(), $"FillMyADT-EdgeTests-{Guid.NewGuid():N}");
    private readonly SqliteConnection _connection;

    public EdgeEventSourceTests()
    {
        Directory.CreateDirectory(_profile);
        _connection = new SqliteConnection($"Data Source={Path.Combine(_profile, "History")};Pooling=False");
        _connection.Open();
        using var command = _connection.CreateCommand();
        command.CommandText = """
            CREATE TABLE urls (id INTEGER PRIMARY KEY, url TEXT, title TEXT, visit_count INTEGER);
            CREATE TABLE visits (url INTEGER, visit_time INTEGER, visit_duration INTEGER);
            """;
        command.ExecuteNonQuery();
    }

    [Theory]
    [InlineData(60, 15)]
    [InlineData(900, 15)]
    [InlineData(901, 30)]
    [InlineData(1200, 30)]
    [InlineData(1201, 30)]
    [InlineData(1202, 15)]
    [InlineData(3600, 15)]
    public async Task CreationDurationUsesBoundedVisitTimestampsNotTabDwell(int lastVisitSeconds, int expectedMinutes)
    {
        AddTicket(Day.AddHours(8), "43023");
        var start = Day.AddHours(15).AddMinutes(30);
        AddVisit(start, FormUrl, FormTitle, durationSeconds: 0);
        AddTicket(start.AddSeconds(1), "43067", durationSeconds: 36000);
        AddTicket(start.AddSeconds(lastVisitSeconds), "43067");

        var events = await ReadAsync();

        AssertCreation(events, "43067", start, expectedMinutes);
    }

    [Fact]
    public async Task CreationWithFollowUpVisitsTakesThirtyMinutesAndIsBookedOnTheNewTicket()
    {
        AddTicket(Day.AddHours(7).AddMinutes(42), "43023");
        AddTicket(Day.AddHours(15).AddMinutes(26).AddSeconds(24), "36349");
        AddVisit(Day.AddHours(15).AddMinutes(27).AddSeconds(8), FormUrl, FormTitle, 65);
        AddTicket(Day.AddHours(15).AddMinutes(28).AddSeconds(13), "43067", 945);
        AddTicket(Day.AddHours(15).AddMinutes(43).AddSeconds(59), "43067", 32);
        AddTicket(Day.AddHours(15).AddMinutes(44).AddSeconds(32), "43067", 601);
        AddTicket(Day.AddHours(16).AddMinutes(10), "43080");

        var events = await ReadAsync();

        AssertCreation(events, "43067", Day.AddHours(15).AddMinutes(30), 30);
        Assert.DoesNotContain(events, e => e.EventType is EventType.TicketStart or EventType.TicketEnd
            && e.Tickets.Contains("43067"));
        Assert.Contains(events, e => e.EventType == EventType.TicketStart
            && TicketParser.Format(e.Tickets) == "#36349, #43080");

        var day = new DayBuilder(DateOnly.FromDateTime(Day)).Boot("14:00")
            .Commit("14:30", "Other implementation", "43067").Shutdown("17:00").With(events);
        var exports = await AdtPipeline.ExportAsync(day);
        var creation = Assert.Single(exports, e => e.Dokumentation == CreationText);
        Assert.Equal(new TimeOnly(15, 30), creation.Beginn);
        Assert.Equal(new TimeOnly(16, 00), creation.Ende);
        Assert.Equal(0.5, creation.Dauer);
        Assert.Equal("#43067", creation.Projekt);
        Assert.Equal("INFG", creation.Betrieb);
        Assert.Equal(TimeSlotCategory.TicketCreation, creation.TimeSlot.Category);
        Assert.Equal("Edge Browser", creation.TimeSlot.Source);
    }

    [Theory]
    [InlineData(FormUrl, FormTitle, "42999", 1, false)]
    [InlineData(FormUrl, FormTitle, "43067", 1, true)]
    [InlineData(FormUrl, FormTitle, "43067", 31, false)]
    [InlineData("https://example.invalid/issues/new?redmine.mp2.at", FormTitle, "43067", 1, false)]
    [InlineData("https://redmine.mp2.at/projects/infomed-gast/issues", FormTitle, "43067", 1, false)]
    [InlineData(FormUrl, "Tickets - info.Gast", "43067", 1, false)]
    public async Task AmbiguousOrInvalidCreationEvidenceIsNotPromoted(string url, string title, string ticket, int delay, bool alreadySeen)
    {
        AddTicket(Day.AddHours(8), alreadySeen ? ticket : "43000");
        AddVisit(Day.AddHours(15), url, title);
        AddTicket(Day.AddHours(15).AddMinutes(delay), ticket);

        var events = await ReadAsync();

        Assert.DoesNotContain(events, e => e.EventType is EventType.TicketCreationStart or EventType.TicketCreationEnd);
        // The visits are still counted as ticket management
        Assert.Contains(events, e => e.EventType == EventType.TicketStart && e.Tickets.Contains(ticket));
    }

    [Fact]
    public async Task AnAbandonedFormDoesNotClaimALaterTicketAfterAnOlderTicket()
    {
        AddTicket(Day.AddHours(8), "43023");
        AddVisit(Day.AddHours(15), FormUrl, FormTitle);
        AddTicket(Day.AddHours(15).AddMinutes(1), "36349");
        AddTicket(Day.AddHours(15).AddMinutes(2), "43067");

        var events = await ReadAsync();

        Assert.DoesNotContain(events, e => e.EventType == EventType.TicketCreationStart);
    }

    [Fact]
    public async Task AnotherTicketEndsTheCreationSession()
    {
        var start = Day.AddHours(15);
        AddVisit(start, FormUrl, FormTitle);
        AddTicket(start.AddMinutes(1), "43067");
        AddTicket(start.AddMinutes(5), "36349");
        AddTicket(start.AddMinutes(20), "43067");

        var events = await ReadAsync();

        AssertCreation(events, "43067", start, 15);
        Assert.Contains(events, e => e.EventType == EventType.TicketStart
            && TicketParser.Format(e.Tickets) == "#36349, #43067");
    }

    [Fact]
    public async Task FormsDoNotMatchTicketsOnTheNextDay()
    {
        AddVisit(Day.AddHours(23).AddMinutes(55), FormUrl, FormTitle);
        AddTicket(Day.AddDays(1).AddMinutes(1), "43067");

        var events = await ReadAsync(Day.AddDays(2));

        Assert.DoesNotContain(events, e => e.EventType == EventType.TicketCreationStart);
    }

    [Fact]
    public async Task FormWithoutResultDoesNotCreateAnEvent()
    {
        AddVisit(Day.AddHours(15), FormUrl, FormTitle);

        Assert.Empty(await ReadAsync());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CreationRespectsConfiguredDomainFilters(bool excluded)
    {
        AddVisit(Day.AddHours(15), FormUrl, FormTitle);
        AddTicket(Day.AddHours(15).AddMinutes(1), "43067");
        var config = new EdgeEventSourceConfig
        {
            ProfilePath = _profile,
            IncludeDomains = excluded ? [] : ["tfs.mp2.at"],
            ExcludeDomains = excluded ? ["redmine.mp2.at"] : []
        };

        var events = await new EdgeEventSource(config).GetEventsAsync(Day, Day.AddDays(1), TestContext.Current.CancellationToken);

        Assert.Empty(events);
    }

    [Fact]
    public async Task CreationYieldsToCalendarMeetingsWithoutChangingItsDescriptionOrTicket()
    {
        AddVisit(Day.AddHours(15).AddMinutes(30), FormUrl, FormTitle);
        AddTicket(Day.AddHours(15).AddMinutes(31), "43067");
        AddTicket(Day.AddHours(15).AddMinutes(46), "43067");
        var events = await ReadAsync();
        var day = new DayBuilder(DateOnly.FromDateTime(Day)).Boot("14:00").Shutdown("17:00")
            .Meeting("15:45", "16:00", "Daily").With(events);

        var rows = await AdtPipeline.ExportLinesAsync(day);

        Assert.Contains("15:30-15:45 WV INFG #43067 | Ticketerstellung und Beschreibung", rows);
        Assert.Contains("15:45-16:00 WV MP2 01-DEV-interneAbstimmungen | Daily", rows);
    }

    [Fact]
    public async Task MultipleCreationsKeepTheirOwnTicketsAndDurations()
    {
        AddVisit(Day.AddHours(15), FormUrl, FormTitle);
        AddTicket(Day.AddHours(15).AddMinutes(1), "43067");
        AddVisit(Day.AddHours(15).AddMinutes(16), FormUrl, FormTitle);
        AddTicket(Day.AddHours(15).AddMinutes(17), "43068");
        AddTicket(Day.AddHours(15).AddMinutes(33), "43068");
        var events = await ReadAsync();

        Assert.Equal(4, events.Count);
        AssertCreation(events, "43067", Day.AddHours(15), 15);
        AssertCreation(events, "43068", Day.AddHours(15).AddMinutes(15), 30);
    }

    [Fact]
    public async Task TfsPageTitleIsKeptAndDecidesTheBetrieb()
    {
        var tfsUrl = "https://tfs.mp2.at/workitems/edit/123";
        var title = "Feature #12345: infomed.therapy update";
        AddVisit(Day.AddHours(9), tfsUrl, title);
        AddVisit(Day.AddHours(9).AddMinutes(15), tfsUrl, title);

        var events = await ReadAsync();
        var startEvent = Assert.Single(events, e => e.EventType == EventType.ReviewStart);
        Assert.Equal(tfsUrl, startEvent.Details["Url1"]);
        Assert.Equal(title, startEvent.Details["PageTitle"]);

        var day = new DayBuilder(DateOnly.FromDateTime(Day)).Boot("08:00").Shutdown("10:00").With(events);
        var exports = await AdtPipeline.ExportAsync(day);
        var tfsEntry = Assert.Single(exports, entry => entry.TimeSlot.Category == TimeSlotCategory.TfsWork);

        Assert.Equal("INFT", tfsEntry.Betrieb);
        Assert.Equal(title, tfsEntry.TimeSlot.Details["PageTitle"]);
    }

    [Fact]
    public async Task RedminePageTitleIsKeptAndTicketManagementIsAlwaysInfg()
    {
        var title = "Issue for info.therapy";
        AddVisit(Day.AddHours(9), "https://redmine.mp2.at/issues/12345", title);

        var events = await ReadAsync();
        var startEvent = Assert.Single(events, e => e.EventType == EventType.TicketStart);
        Assert.Equal(title, startEvent.Details["PageTitle1"]);

        var day = new DayBuilder(DateOnly.FromDateTime(Day)).Boot("08:00").Shutdown("10:00").With(events);
        var exports = await AdtPipeline.ExportAsync(day);
        var redmineEntry = Assert.Single(exports, entry => entry.TimeSlot.Category == TimeSlotCategory.RedmineTickets);

        // Ticket management is booked on the fixed INFG ticket #23755, whatever the viewed tickets are about
        Assert.Equal("INFG", redmineEntry.Betrieb);
        Assert.Equal(title, redmineEntry.TimeSlot.Details["PageTitle1"]);
    }

    private async Task<List<Event>> ReadAsync(DateTime? end = null) =>
        (await new EdgeEventSource(new EdgeEventSourceConfig { ProfilePath = _profile })
            .GetEventsAsync(Day, end ?? Day.AddDays(1).AddTicks(-1), TestContext.Current.CancellationToken)).ToList();

    private static void AssertCreation(List<Event> events, string ticket, DateTime start, int minutes)
    {
        var pair = events.Where(e => e.EventType is EventType.TicketCreationStart or EventType.TicketCreationEnd
            && e.Ticket == ticket).OrderBy(e => e.Timestamp).ToList();
        Assert.Equal(2, pair.Count);
        Assert.Equal(EventType.TicketCreationStart, pair[0].EventType);
        Assert.Equal(EventType.TicketCreationEnd, pair[1].EventType);
        Assert.Equal(start, pair[0].Timestamp);
        Assert.Equal(start.AddMinutes(minutes), pair[1].Timestamp);
        Assert.All(pair, e =>
        {
            Assert.Equal(CreationText, e.Description);
            Assert.Equal(ticket, e.Ticket);
            Assert.Equal("redmine.mp2.at", e.Details["Domain"]);
            Assert.Equal(FormUrl, e.Details["Url1"]);
        });
    }

    private void AddTicket(DateTime time, string ticket, int durationSeconds = 20) =>
        AddVisit(time, $"https://redmine.mp2.at/issues/{ticket}", $"Feature/Change #{ticket}: Example", durationSeconds);

    private void AddVisit(DateTime time, string url, string title, int durationSeconds = 20)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = """
            INSERT INTO urls (url,title,visit_count) VALUES (@url,@title,1);
            INSERT INTO visits (url,visit_time,visit_duration) VALUES (last_insert_rowid(),@time,@duration);
            """;
        command.Parameters.AddWithValue("@url", url);
        command.Parameters.AddWithValue("@title", title);
        command.Parameters.AddWithValue("@time", new DateTimeOffset(time).ToUnixTimeMilliseconds() * 1000 + 11644473600000000);
        command.Parameters.AddWithValue("@duration", (long)durationSeconds * 1000000);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _connection.Dispose();
        Directory.Delete(_profile, recursive: true);
    }
}

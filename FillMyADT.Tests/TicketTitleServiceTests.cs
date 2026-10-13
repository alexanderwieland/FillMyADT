using FillMyADT.Helper;
using FillMyADT.Models;
using FillMyADT.Services;
using FillMyADT.Services.BrowserHistory;

namespace FillMyADT.Tests;

public class TicketTitleServiceTests
{
    [Theory]
    [InlineData("Feature/Change #37259: infomed.Gast - Vorlagen - Gruppierung - Nuhr - Einführung - Projektplattform", "37259",
        "infomed.Gast - Vorlagen - Gruppierung - Nuhr - Einführung")]
    [InlineData("Support #43156: Bad Gleichenberg: Infomed sehr langsam!!! - Infomed - 670 - BG - Projektplattform", "43156",
        "Bad Gleichenberg: Infomed sehr langsam!!! - Infomed - 670 - BG")]
    [InlineData("Neues Ticket - Projektplattform", "37259", null)]
    [InlineData("Feature/Change #11111: Other ticket - Projektplattform", "37259", null)]
    public void RedmineTitleIsReducedToSubject(string title, string ticket, string? expected) =>
        Assert.Equal(expected, TicketTitleService.ParseRedmineTitle(title, ticket));

    [Theory]
    [InlineData("Pull request 4001: #37259 Added GetJobsByGroupKey method and cleanup - Repos", "37259", "Added GetJobsByGroupKey method and cleanup")]
    [InlineData("Pull request 3998: #42899: Refactored Templates - Repos", "42899", "Refactored Templates")]
    public void PullRequestTitleGivesTicketAndSubject(string title, string ticket, string subject) =>
        Assert.Equal((ticket, subject), TicketTitleService.ParsePullRequestTitle(title));

    [Fact]
    public void PullRequestTitleWithoutTicketIsIgnored() =>
        Assert.Null(TicketTitleService.ParsePullRequestTitle("Pull request 4001: Cleanup - Repos"));

    [Fact]
    public void RedmineTitlesWinOverPullRequestsAndNewestPageWins()
    {
        var titles = TicketTitleService.BuildTitles(
        [
            ("https://tfs.mp2.at/MP2/DEV/_git/MP2.Jobs/pullrequest/4001", "Pull request 4001: #37259 Added GetJobsByGroupKey - Repos"),
            ("https://tfs.mp2.at/MP2/DEV/_git/MP2.Gast/pullrequest/3933", "Pull request 3933: #39230 Refactored and extended filters - Repos"),
            ("https://redmine.mp2.at/issues/37259#change-1", "Feature/Change #37259: Vorlagen - Gruppierung (renamed) - Projektplattform"),
            ("https://redmine.mp2.at/issues/37259", "Feature/Change #37259: Vorlagen - Gruppierung - Projektplattform")
        ]);

        Assert.Equal("Vorlagen - Gruppierung (renamed)", titles["37259"]);
        Assert.Equal("Refactored and extended filters", titles["39230"]);
        Assert.Equal(2, titles.Count);
    }

    [Fact]
    public void TicketsAreStoredWithoutHashAndFormattedWithHash()
    {
        var slot = new TimeSlot
        {
            Date = new DateOnly(2026, 11, 4),
            StartTime = new TimeOnly(8, 0),
            EndTime = new TimeOnly(9, 0),
            Text = "Work",
            Tickets = ["#42808", " 42899", "", "#37259"]
        };

        Assert.Equal(["42808", "42899", "37259"], slot.Tickets);
        Assert.Equal("#42808, #42899, #37259", slot.TicketNr);
        Assert.Null((slot with { Tickets = [] }).TicketNr);
    }

    [Fact]
    public void RedmineIssueUrlUsesTicketNumber() =>
        Assert.Equal("https://redmine.mp2.at/issues/37259", TicketParser.RedmineIssueUrl("37259"));
}

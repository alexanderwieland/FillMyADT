using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using FillMyADT.Services;
using FillMyADT.Services.EventSources;
using static FillMyADT.Tests.DayBuilder;
using Transition = FillMyADT.Services.EventSources.WindowsEventSource.Transition;

namespace FillMyADT.Tests;

/// <summary>
/// End-to-end scenarios: input events of a day -> expected ADT export rows
/// </summary>
public class DayScenarioTests
{
    private static readonly DateOnly Monday = new(2026, 10, 5);

    [Fact]
    public async Task WhenRegularOfficeDayThenMeetingsLunchAndTicketWorkAreExported()
    {
        var day = new DayBuilder(Monday)
            .Boot("07:47")
            .Lunch("12:00", "12:30")
            .Meeting("10:30", "11:00", "Daily")
            .Commit("09:00", "12345 Fix login", ticket: "12345")
            .Shutdown("16:32");

        Assert.Equal(
        [
            "07:50-08:00 WV MP2 02-ORGA-Divers | ",
            "08:00-10:30 WV MIW #12345 | Umsetzung",
            "10:30-11:00 WV MP2 01-DEV-interneAbstimmungen | Daily",
            "11:00-12:00 WV MIW #12345 | Umsetzung",
            "12:30-16:30 WV MIW #12345 | Umsetzung",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenCommitTicketChangesThenWorkGapIsSplitByTicket()
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Checkout("08:15", "ap/#42854-3", ticket: "42854")
            .Commit("09:08", "#39257 Add operating hours", ticket: "39257")
            .Commit("10:30", "#39257 Follow-up", ticket: "39257")
            .Shutdown("11:00");

        Assert.Equal(
        [
            "08:00-08:15 WV MP2 02-ORGA-Divers | ",
            "08:15-09:15 WV MIW #42854 | Umsetzung",
            "09:15-11:00 WV MIW #39257 | Umsetzung",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenDetachedCheckoutAndRebaseOccurThenNoTemporaryTicketSlotsAreCreated()
    {
        const string detachedHash = "9962e44dcb74c7dcc0d2e7ca7de2264c2ae2e9a5";
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Checkout("08:15", "ap/#42854-3", ticket: "42854")
            .Checkout("08:50", detachedHash, description: $"checkout: moving from ap/#42854-3 to {detachedHash}")
            .Checkout("08:54", "ap/#42854-3", ticket: "42854")
            .Rebase("09:30", "origin/ap/#41048", ticket: "41048", "Rebase onto #41048")
            .Rebase("09:32", "ap/#42854-3", ticket: "42854", "Rebase finished: ap/#42854-3")
            .Commit("10:00", "#39257 Add operating hours", ticket: "39257")
            .Shutdown("11:00");

        Assert.Equal(
        [
            "08:00-08:15 WV MP2 02-ORGA-Divers | ",
            "08:15-10:00 WV MIW #42854 | Umsetzung",
            "10:00-11:00 WV MIW #39257 | Umsetzung",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenEarlierWorkHasNoTicketThenItDoesNotBorrowLaterTicketCommitDescription()
    {
        var day = new DayBuilder(Monday)
            .Boot("07:49")
            .Meeting("08:20", "08:30", "Morning meeting")
            .Checkout("08:19:17", "master")
            .Checkout("08:49:49", "aw/#42899", ticket: "42899")
            .Commit("16:50", "fixes and improivements", ticket: "42899")
            .Shutdown("16:59");

        // Before the #42899 checkout the work has no ticket and keeps the generic text
        Assert.Equal(
        [
            "07:50-08:00 WV MP2 02-ORGA-Divers | ",
            "08:00-08:20 WV MIW MIMWART | Work",
            "08:20-08:30 WV MP2 01-DEV-interneAbstimmungen | Morning meeting",
            "08:30-08:45 WV MIW MIMWART | Work",
            "08:45-11:30 WV MIW #42899 | Umsetzung",
            "12:00-16:55 WV MIW #42899 | Umsetzung",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenBranchNameHasNoTicketThenWorkTakesTheTicketOfItsCommits()
    {
        // Like 09.11.2026: work from 07:45, the first checkout at 09:38 goes to a branch without ticket in its name,
        // the commit on that branch at 09:53 is "#37259 ...", then ap/#42907 and back right before 10:00.
        // master was checked out at 09:50, but the #37259 commit at 09:53 falls into that quarter hour too.
        var day = new DayBuilder(Monday)
            .Boot("07:28")
            .Meeting("10:30", "11:00", "DEV-Sprint")
            .Checkout("09:38:10", "claude/template-changekey")
            .Checkout("09:50:22", "master")
            .Commit("09:53:39", "#37259 Template run dialog", ticket: "37259", branch: "claude/template-changekey")
            .Checkout("10:00:26", "ap/#42907", ticket: "42907")
            .Checkout("10:00:41", "claude/template-changekey")
            .Shutdown("12:00");

        Assert.Equal(
        [
            "07:30-07:45 WV MP2 02-ORGA-Divers | ",
            "07:45-10:30 WV MIW #37259 | Umsetzung",
            "10:30-11:00 WV MP2 01-DEV-interneAbstimmungen | DEV-Sprint",
            "11:00-11:30 WV MIW #37259 | Umsetzung",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenOnlyCheckoutsRemainThenWorkTakesTheTicketOfTheBranchItCameFrom()
    {
        // The same morning after an afternoon rebase squashed the 09:53 commit away: only the checkouts are left.
        // - before 09:38 the branch was aw/#37259_3 ("moving from aw/#37259_3")
        // - claude/template-changekey has no ticket, but was entered from aw/#37259_3
        // - the ten minutes on master and the seconds on ap/#42907 don't interrupt the #37259 work
        var day = new DayBuilder(Monday)
            .Boot("07:28")
            .Meeting("10:30", "11:00", "DEV-Sprint")
            .Checkout("09:38:10", "claude/template-changekey", from: "aw/#37259_3")
            .Checkout("09:50:22", "master", from: "claude/template-changekey")
            .Checkout("10:00:26", "ap/#42907", ticket: "42907", from: "master")
            .Checkout("10:00:41", "claude/template-changekey", from: "ap/#42907")
            .Shutdown("12:00");

        Assert.Equal(
        [
            "07:30-07:45 WV MP2 02-ORGA-Divers | ",
            "07:45-10:30 WV MIW #37259 | Umsetzung",
            "10:30-11:00 WV MP2 01-DEV-interneAbstimmungen | DEV-Sprint",
            "11:00-11:30 WV MIW #37259 | Umsetzung",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Theory]
    [InlineData("09:00", "10:00", "08:15-09:00 WV MIW #12345 | Umsetzung", "09:00-10:00 WV MIW MIMWART | Work")] // a full hour on master is its own work
    [InlineData("09:00", "09:15", "08:15-11:00 WV MIW #12345 | Umsetzung", null)] // a quarter hour on master is not
    public async Task ShortStintOnMasterDoesNotInterruptTicketWork(string toMaster, string back, string expectedFirst, string? expectedSecond)
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Checkout("08:15", "aw/#12345", ticket: "12345")
            .Checkout(toMaster, "master", from: "aw/#12345")
            .Checkout(back, "aw/#12345", ticket: "12345", from: "master")
            .Shutdown("11:00");

        var lines = await AdtPipeline.ExportLinesAsync(day);

        Assert.Equal(expectedFirst, lines[1]);
        if (expectedSecond != null)
            Assert.Equal(expectedSecond, lines[2]);
    }

    [Theory]
    [InlineData("12:30", "12:50", "12:15")] // like 09.11.2026: first Redmine visit 12:34, nothing else after lunch -> right after lunch
    [InlineData("12:30", "12:20", "12:15")] // work (a commit) before the visit: still right after lunch
    [InlineData("12:45", "13:10", "12:15")] // more than a quarter hour after lunch: still right after lunch
    public async Task TicketManagementRightAfterLunchClosesTheGap(string blockStart, string commitTime, string expectedStart)
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Lunch("11:30", "12:15")
            .RedmineTickets(blockStart, Time(blockStart).AddMinutes(15).ToString("HH:mm"), "37259", "39230")
            .Commit(commitTime, "#37259 Added Template uniqueness", ticket: "37259")
            .Shutdown("14:00");

        var slots = await new EventToTimeSpanConverter().ConvertEventsToTimeSlotsAsync(day.Build(), TestContext.Current.CancellationToken);

        var ticketManagement = Assert.Single(slots, slot => slot.Category == TimeSlotCategory.RedmineTickets);
        Assert.Equal(Time(expectedStart), ticketManagement.StartTime);
        Assert.Equal(TimeSpan.FromMinutes(15), ticketManagement.Duration);
    }

    /// <summary>
    /// Like 23.11.2026: a review and commits come between lunch and the first Redmine visit.
    /// Ticket management still comes first after lunch; the review moves behind it with its duration.
    /// </summary>
    [Fact]
    public async Task TicketManagementComesBeforeReviewAfterLunch()
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Lunch("11:30", "12:15")
            .Review("12:15", "12:30", "40000", "#40000: Pull request 4065")
            .Commit("12:16:54", "#37259 Added template automation", ticket: "37259")
            .Commit("12:38:40", "#37259 Minor improvements", ticket: "37259")
            .RedmineTickets("12:45", "13:00", "37259", "43164", "43477", "43567")
            .Shutdown("14:00");

        var slots = await new EventToTimeSpanConverter().ConvertEventsToTimeSlotsAsync(day.Build(), TestContext.Current.CancellationToken);

        var afterLunch = slots.SkipWhile(slot => slot.Category != TimeSlotCategory.Break).Skip(1).ToList();
        Assert.Equal((TimeSlotCategory.RedmineTickets, Time("12:15"), Time("12:30")), (afterLunch[0].Category, afterLunch[0].StartTime, afterLunch[0].EndTime));
        Assert.Equal((Time("12:30"), Time("12:45"), "#40000: Pull request 4065"), (afterLunch[1].StartTime, afterLunch[1].EndTime, afterLunch[1].Text));
    }

    [Fact]
    public async Task WhenMeetingFollowsLunchThenTicketManagementStays()
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Lunch("11:30", "12:15")
            .Meeting("12:15", "12:45", "Daily")
            .RedmineTickets("13:30", "13:45", "37259", "39230")
            .Commit("13:10", "#37259 Added template automation", ticket: "37259")
            .Shutdown("15:00");

        var slots = await new EventToTimeSpanConverter().ConvertEventsToTimeSlotsAsync(day.Build(), TestContext.Current.CancellationToken);

        var ticketManagement = Assert.Single(slots, slot => slot.Category == TimeSlotCategory.RedmineTickets);
        Assert.Equal(Time("13:30"), ticketManagement.StartTime);
    }

    [Fact]
    public async Task WhenWorkHasNoTicketThenMaintenanceProjectIsExported()
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Lunch("12:00", "12:30")
            .Shutdown("13:00");

        Assert.Equal(
        [
            "08:00-08:15 WV MP2 02-ORGA-Divers | ",
            "08:15-12:00 WV MIW MIMWART | Work",
            "12:30-13:00 WV MIW MIMWART | Work",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenHomeofficeDayThenAllRowsAreHome()
    {
        var day = new DayBuilder(Monday)
            .HomeofficeDay()
            .Boot("07:47")
            .Lunch("12:00", "12:30")
            .Shutdown("16:32");

        var locations = (await AdtPipeline.ExportAsync(day)).Select(e => e.Ort).Distinct();

        Assert.Equal([Location.HOME], locations);
    }

    [Fact]
    public async Task WhenHolidayThenSingleAbsenceRowWithConfiguredWorkHours()
    {
        var day = new DayBuilder(Monday).HolidayDay().Boot("07:47").Shutdown("16:32");

        Assert.Equal(["08:00-14:24 ABW MP2 04-ABW-Urlaub | Urlaub"], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenZeitausgleichThenSingleZeroDurationAbsenceRow()
    {
        var day = new DayBuilder(Monday).ZeitausgleichDay();

        Assert.Equal(["00:00-00:00 ABW MP2 04-ABW-Zeitausgleich | ZA"], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenNoBootEventThenNothingIsExported()
    {
        var day = new DayBuilder(Monday).Meeting("10:00", "11:00", "Daily");

        Assert.Empty(await AdtPipeline.ExportAsync(day));
    }

    /// <summary>
    /// Regression: the machine slept 09:53-14:21 while in meetings. This must not be treated as
    /// "left the office" - meetings and lunch stay and nothing is marked as HOME.
    /// </summary>
    [Fact]
    public async Task WhenMachineSleepsDuringTheDayThenMeetingsAreKeptAndLocationStaysOffice()
    {
        var day = new DayBuilder(Monday)
            .With(Windows(Monday, ("07:47", Transition.Wake), ("09:53", Transition.Sleep), ("14:21", Transition.Wake), ("17:34", Transition.Sleep)))
            .Meeting("10:30", "11:00", "DEV-Sprint")
            .Meeting("13:00", "13:30", "Status-Meeting");

        Assert.Equal(
        [
            "07:50-08:00 WV MP2 02-ORGA-Divers | ",
            "08:00-10:30 WV MIW MIMWART | Work",
            "10:30-11:00 WV MP2 01-DEV-interneAbstimmungen | DEV-Sprint",
            "11:00-12:00 WV MIW MIMWART | Work",
            "12:30-13:00 WV MIW MIMWART | Work",
            "13:00-13:30 WV MP2 01-DEV-interneAbstimmungen | Status-Meeting",
            "13:30-17:30 WV MIW MIMWART | Work",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenStandbyLunchOverlapsMeetingsThenBreakMovesToGapWithoutDroppingTicketWork()
    {
        var date = new DateOnly(2026, 10, 21);
        var day = new DayBuilder(date)
            .With(Windows(date, ("08:32", Transition.Wake), ("11:48", Transition.Sleep), ("12:48", Transition.Wake), ("16:01", Transition.Sleep)))
            .Meeting("11:30", "11:45", "Online training")
            .Meeting("12:00", "12:30", "Team meeting")
            .RedmineTickets("13:00", "13:30", "36349", "38520")
            .TicketCreation("13:30", "13:45", "43164");

        var slots = await new EventToTimeSpanConverter(configurationService: AdtPipeline.CreateConfiguration())
            .ConvertEventsToTimeSlotsAsync(day.Build(), TestContext.Current.CancellationToken);

        var lunch = Assert.Single(slots, slot => slot.Category == TimeSlotCategory.Break);
        Assert.Equal((Time("12:30"), Time("13:00")), (lunch.StartTime, lunch.EndTime));
        Assert.Contains(slots, slot => slot.Category == TimeSlotCategory.RedmineTickets
            && (slot.StartTime, slot.EndTime) == (Time("13:00"), Time("13:30")));
        Assert.Contains(slots, slot => slot.Category == TimeSlotCategory.TicketCreation
            && (slot.StartTime, slot.EndTime) == (Time("13:30"), Time("13:45")));
    }

    [Fact]
    public async Task WhenShutDownInTheEveningAndRestartedLaterThenOffTimeIsCutAndLaterWorkIsHome()
    {
        var day = new DayBuilder(Monday)
            .With(Windows(Monday, ("07:47", Transition.Wake), ("17:00", Transition.Sleep), ("20:00", Transition.Wake), ("21:00", Transition.Sleep)));

        Assert.Equal(
        [
            "07:50-08:00 WV MP2 02-ORGA-Divers | ",
            "08:00-12:00 WV MIW MIMWART | Work",
            "12:30-17:00 WV MIW MIMWART | Work",
            "20:00-21:00 HOME MIW MIMWART | Work",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    /// <summary>
    /// Like 30.11.2026: standby from 13:53 for a meeting at 14:00, later only short wake-ups with a commit at 17:17.
    /// The meeting and the commit extend the day; the idle time between them is not booked.
    /// </summary>
    [Fact]
    public async Task WhenMeetingAndCommitFollowTheShutdownThenTheyExtendTheDayWithoutTheIdleTime()
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Lunch("12:00", "12:30")
            .Meeting("14:00", "15:00", "Workshop")
            .Commit("17:17", "#12345 Fix login", ticket: "12345")
            .Shutdown("13:53");

        Assert.Equal(
        [
            "08:00-08:15 WV MP2 02-ORGA-Divers | ",
            "08:15-12:00 WV MIW #12345 | Umsetzung",
            "12:30-14:00 WV MIW #12345 | Umsetzung",
            "14:00-15:00 WV MP2 01-DEV-interneAbstimmungen | Workshop",
            "17:15-17:20 WV MIW #12345 | Umsetzung",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    [Fact]
    public async Task WhenMeetingStartsLongAfterTheShutdownThenItIsNotExported()
    {
        var day = new DayBuilder(Monday)
            .Boot("08:00")
            .Lunch("12:00", "12:30")
            .Meeting("17:00", "18:00", "Late meeting")
            .Shutdown("15:00");

        Assert.Equal(
        [
            "08:00-08:15 WV MP2 02-ORGA-Divers | ",
            "08:15-12:00 WV MIW MIMWART | Work",
            "12:30-15:00 WV MIW MIMWART | Work",
        ], await AdtPipeline.ExportLinesAsync(day));
    }

    private static IReadOnlyList<Event> Windows(DateOnly date, params (string Time, Transition Kind)[] transitions) =>
        new WindowsEventSource(new WindowsEventSourceConfig())
            .CreateEventsFromTransitions(transitions.Select(t => (date.ToDateTime(Time(t.Time)), t.Kind)));
}

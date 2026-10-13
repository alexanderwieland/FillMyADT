using FillMyADT.Models;
using FillMyADT.Models.Configuration;
using Serilog;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace FillMyADT.Services.EventSources;

/// <summary>
/// Event source that reads calendar appointments from classic Outlook via COM Interop.
/// Meetings become start/end event pairs; whole-day "{initials} - HO/Urlaub/ZA" entries become special day events.
/// </summary>
[SupportedOSPlatform("windows")]
public class OutlookEventSource : IEventSource
{
    private static readonly ILogger Log = Serilog.Log.ForContext<OutlookEventSource>();

    private static readonly Guid OutlookClsid = new("0006F03A-0000-0000-C000-000000000046");
    private const int OlFolderCalendar = 9;
    private const int OlMeetingCanceled = 5;
    private const int OlMeetingReceivedAndCanceled = 7;
    private const int OlResponseDeclined = 4;
    private const string TeamsUrlPrefix = "https://teams.microsoft.com";

    private readonly OutlookEventSourceConfig _config;

    /// <summary>
    /// Whole-day event subjects ("{initials} - {suffix}") and the special event type they map to
    /// </summary>
    private readonly Dictionary<string, EventType> _specialEventNames;

    public const string SourceName = "Outlook Calendar";

    public string Name => SourceName;

    public string Icon => "img/sources/outlook.svg";

    public OutlookEventSource(OutlookEventSourceConfig config, AppConfiguration appConfig)
    {
        ArgumentNullException.ThrowIfNull(config);
        ArgumentNullException.ThrowIfNull(appConfig);

        _config = config;
        _specialEventNames = new Dictionary<string, EventType>(StringComparer.OrdinalIgnoreCase);
        // First wins, like the former if-chain, should suffixes collide
        _specialEventNames.TryAdd($"{appConfig.Initials} - {config.HomeOfficeSuffix}", EventType.SpecialWholeDayHomeoffice);
        _specialEventNames.TryAdd($"{appConfig.Initials} - {config.HolidaySuffix}", EventType.SpecialWholeDayHoliday);
        _specialEventNames.TryAdd($"{appConfig.Initials} - {config.ZeitausgleichSuffix}", EventType.SpecialWholeDayZeitausgleich);
    }

    public async Task<bool> IsAvailableAsync(CancellationToken cancellationToken = default)
    {
        if (!_config.IsEnabled)
            return false;

        return await Task.Run(() =>
        {
            try
            {
                var outlook = TryGetActiveOutlook();
                if (outlook != null)
                {
                    Marshal.ReleaseComObject(outlook);
                    Log.Information("Classic Outlook Desktop is running and available");
                    return true;
                }

                if (!_config.RequireRunningInstance && Type.GetTypeFromProgID("Outlook.Application") != null)
                {
                    Log.Information("Classic Outlook Desktop is installed");
                    return true;
                }

                Log.Debug("Classic Outlook not available");
            }
            catch
            {
                Log.Debug("COM interop check failed");
            }

            return false;
        }, cancellationToken);
    }

    public async Task<IEnumerable<Event>> GetEventsAsync(DateTime startDate, DateTime endDate, CancellationToken cancellationToken = default)
    {
        if (!_config.IsEnabled)
            return [];

        return await Task.Run(() =>
        {
            var events = new List<Event>();
            try
            {
                ReadCalendar(events, startDate, endDate, cancellationToken);
                Log.Information("Retrieved {Count} calendar events from Outlook via COM", events.Count(e => e.EventType != EventType.CalendarMeetingEnd));
            }
            catch (COMException ex)
            {
                Log.Error(ex, "COM error accessing Outlook. Make sure classic Outlook Desktop is running.");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "Error retrieving Outlook calendar events");
            }
            return events;
        }, cancellationToken);
    }

    /// <summary>
    /// Add the events of all calendar items overlapping the date range (recurrences included) to <paramref name="events"/>
    /// </summary>
    private void ReadCalendar(List<Event> events, DateTime startDate, DateTime endDate, CancellationToken cancellationToken)
    {
        dynamic? outlook = null, ns = null, calendarFolder = null, items = null, restrictedItems = null;
        try
        {
            outlook = ConnectToOutlook();
            if (outlook == null)
                return;

            ns = outlook.GetNamespace("MAPI");
            calendarFolder = ns.GetDefaultFolder(OlFolderCalendar);
            items = calendarFolder.Items;
            items.Sort("[Start]");
            items.IncludeRecurrences = true;

            // Items overlapping the range: start before the next day, end after the range start.
            // This also catches all-day events, whose End is midnight of the next day.
            // Outlook's Restrict parses dates with the system locale, so current-culture "g" is intended here
            var endDateNextDay = endDate.Date.AddDays(1);
            restrictedItems = items.Restrict($"[Start] < '{endDateNextDay:g}' AND [End] > '{startDate:g}'");
            Log.Debug("Outlook filter: [Start] < '{EndDateNextDay:g}' AND [End] > '{StartDate:g}'", endDateNextDay, startDate);

            foreach (dynamic item in restrictedItems)
            {
                try
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;
                    List<Event> itemEvents = ConvertItem(item);
                    events.AddRange(itemEvents);
                }
                finally
                {
                    if (item != null)
                        Marshal.ReleaseComObject(item);
                }
            }
        }
        finally
        {
            foreach (var comObject in new object?[] { restrictedItems, items, calendarFolder, ns, outlook })
            {
                if (comObject != null)
                    Marshal.ReleaseComObject(comObject);
            }
        }
    }

    /// <summary>
    /// The running Outlook instance, else a newly started one (unless a running instance is required)
    /// </summary>
    private object? ConnectToOutlook()
    {
        var outlook = TryGetActiveOutlook();
        if (outlook != null)
            return outlook;

        if (_config.RequireRunningInstance)
        {
            Log.Warning("Outlook is not running. Please start classic Outlook Desktop (Office 16) before using this feature.");
            return null;
        }

        Log.Debug("Outlook is not running, attempting to start");
        var outlookType = Type.GetTypeFromProgID("Outlook.Application");
        if (outlookType == null)
        {
            Log.Warning("Outlook is not installed");
            return null;
        }

        outlook = Activator.CreateInstance(outlookType);
        if (outlook == null)
        {
            Log.Warning("Failed to create Outlook instance");
            return null;
        }

        LogVersion("Started Outlook version: {Version}", outlook);
        return outlook;
    }

    [DllImport("oleaut32.dll", PreserveSig = false)]
    private static extern void GetActiveObject(ref Guid rclsid, IntPtr pvReserved, [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

    private static object? TryGetActiveOutlook()
    {
        try
        {
            var clsid = OutlookClsid;
            GetActiveObject(ref clsid, IntPtr.Zero, out var outlook);
            LogVersion("Connected to running Outlook version: {Version}", outlook);
            return outlook;
        }
        catch
        {
            return null;
        }
    }

    private static void LogVersion(string messageTemplate, dynamic outlook)
    {
        try
        {
            string version = outlook.Version;
            Log.Information(messageTemplate, version);
        }
        catch
        {
            // Ignore version check errors
        }
    }

    /// <summary>
    /// Events for one calendar item: one special day event, a meeting start/end pair, or none if filtered out
    /// (all-day, cancelled/declined, too short, Teams if excluded)
    /// </summary>
    private List<Event> ConvertItem(dynamic item)
    {
        DateTime start = item.Start;
        DateTime end = item.End;
        string subject = item.Subject ?? "No Subject";
        string location = item.Location ?? string.Empty;
        bool isAllDay = item.AllDayEvent;

        if (isAllDay)
        {
            Log.Debug("Found all-day event: '{Subject}' (EnableSpecialWholeDayEvents={Enable})", subject, _config.EnableSpecialWholeDayEvents);

            if (_config.EnableSpecialWholeDayEvents && IsSpecialWholeDayEvent(subject, out var specialEventType))
                return [CreateEvent(start.Date, specialEventType, subject, new() { ["Location"] = location, ["IsAllDay"] = "True", ["SpecialEvent"] = "True" })];

            if (!_config.IncludeAllDayEvents)
                return [];
        }

        int meetingStatus = item.MeetingStatus;
        int responseStatus = item.ResponseStatus;
        if (meetingStatus is OlMeetingCanceled or OlMeetingReceivedAndCanceled || responseStatus == OlResponseDeclined)
        {
            Log.Debug("Skipping cancelled/declined meeting: {Subject}", subject);
            return [];
        }

        if ((end - start).TotalMinutes < _config.MinimumDurationMinutes)
            return [];

        (bool IsTeamsMeeting, string? Url) teams = ReadTeamsInfo(item);
        var (isTeamsMeeting, teamsUrl) = teams;
        if (isTeamsMeeting && !_config.IncludeTeamsMeetings)
            return [];

        var details = new Dictionary<string, string>
        {
            ["Location"] = location,
            ["IsAllDay"] = isAllDay.ToString(),
            ["IsTeamsMeeting"] = isTeamsMeeting.ToString()
        };
        if (!string.IsNullOrWhiteSpace(teamsUrl))
            details["TeamsMeetingUrl"] = teamsUrl;

        Log.Debug("Added calendar event: {Subject} ({Start} - {End})", subject, start, end);
        return
        [
            CreateEvent(start, EventType.CalendarMeetingStart, subject, details),
            CreateEvent(end, EventType.CalendarMeetingEnd, subject, details)
        ];
    }

    /// <summary>
    /// Whether the item body mentions Teams, and the first Teams link in it
    /// </summary>
    private static (bool IsTeamsMeeting, string? Url) ReadTeamsInfo(dynamic item)
    {
        try
        {
            string body = item.Body ?? string.Empty;
            var isTeamsMeeting = body.Contains("Microsoft Teams", StringComparison.OrdinalIgnoreCase)
                || body.Contains("teams.microsoft.com", StringComparison.OrdinalIgnoreCase);

            var urlStart = body.IndexOf(TeamsUrlPrefix, StringComparison.Ordinal);
            if (!isTeamsMeeting || urlStart < 0)
                return (isTeamsMeeting, null);

            var urlEnd = body.IndexOfAny([' ', '\n', '\r', '<'], urlStart);
            return (true, urlEnd > urlStart ? body[urlStart..urlEnd] : body[urlStart..]);
        }
        catch
        {
            return (false, null); // Ignore body parsing errors
        }
    }

    private Event CreateEvent(DateTime timestamp, EventType eventType, string subject, Dictionary<string, string> details) => new()
    {
        Source = Name,
        Timestamp = timestamp,
        EventType = eventType,
        Description = subject,
        Details = details
    };

    private bool IsSpecialWholeDayEvent(string subject, out EventType eventType)
    {
        if (_specialEventNames.TryGetValue(subject, out eventType))
        {
            Log.Information("Detected {EventType} event: '{Subject}'", eventType, subject);
            return true;
        }

        eventType = EventType.None;
        return false;
    }
}

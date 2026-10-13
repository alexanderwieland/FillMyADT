using FillMyADT.Helper;
using Serilog;

namespace FillMyADT.Services.BrowserHistory;

/// <summary>
/// Ticket subjects taken from the page titles of visited Redmine issues (preferred) and TFS pull requests
/// in the Edge history, so tickets can be shown with their title without a Redmine API key.
/// </summary>
public class TicketTitleService(ConfigurationService configurationService)
{
    private static readonly ILogger Log = Serilog.Log.ForContext<TicketTitleService>();

    private static readonly TimeSpan CacheDuration = TimeSpan.FromMinutes(10);

    private IReadOnlyDictionary<string, string> _titles = new Dictionary<string, string>();
    private DateTime _loadedAt = DateTime.MinValue;

    /// <summary>
    /// Reload the titles from the Edge history if the cached ones are older than 10 minutes.
    /// Nothing is read while the Edge source is disabled.
    /// </summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        var edge = configurationService.Current.Edge;
        if (!edge.IsEnabled || DateTime.Now - _loadedAt < CacheDuration)
            return;

        try
        {
            var pages = await EdgeHistoryReader.ReadTicketPagesAsync(edge.ProfilePath, cancellationToken);
            SetTitles(BuildTitles(pages));
            Log.Information("Loaded {Count} ticket titles from Edge history", _titles.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Could not load ticket titles from Edge history");
        }
    }

    /// <summary>
    /// Replace the known titles (ticket number without '#' -> title) and reset the cache time
    /// </summary>
    public void SetTitles(IReadOnlyDictionary<string, string> titles)
    {
        _titles = titles;
        _loadedAt = DateTime.Now;
    }

    /// <summary>
    /// Title of a ticket (number without '#'); null if unknown
    /// </summary>
    public string? GetTitle(string ticket) => _titles.GetValueOrDefault(ticket);

    /// <summary>
    /// Ticket number -> title. Pages are expected newest first; Redmine titles win over TFS pull request titles.
    /// </summary>
    public static Dictionary<string, string> BuildTitles(IEnumerable<(string Url, string Title)> pages)
    {
        var pageList = pages.ToList();
        var titles = new Dictionary<string, string>();

        foreach (var (url, title) in pageList)
        {
            if (TicketParser.FromBrowserUrl(url) is { } ticket && ParseRedmineTitle(title, ticket) is { } subject)
                titles.TryAdd(ticket, subject);
        }

        foreach (var (url, title) in pageList)
        {
            if (url.Contains(TicketSites.Tfs, StringComparison.OrdinalIgnoreCase) && ParsePullRequestTitle(title) is { } pullRequest)
                titles.TryAdd(pullRequest.Ticket, pullRequest.Subject);
        }

        return titles;
    }

    /// <summary>
    /// "Feature/Change #37259: infomed.Gast - Vorlagen - Nuhr - Projektplattform" -> "infomed.Gast - Vorlagen - Nuhr".
    /// The subject keeps the project names, since both may contain " - " and can't be told apart.
    /// </summary>
    public static string? ParseRedmineTitle(string title, string ticket)
    {
        var marker = $"#{ticket}: ";
        var start = title.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            return null;

        var subject = RemoveSuffix(title[(start + marker.Length)..], " - Projektplattform");
        return string.IsNullOrWhiteSpace(subject) ? null : subject.Trim();
    }

    /// <summary>
    /// "Pull request 4001: #37259 Added GetJobsByGroupKey method - Repos" -> ("37259", "Added GetJobsByGroupKey method")
    /// </summary>
    public static (string Ticket, string Subject)? ParsePullRequestTitle(string title)
    {
        if (TicketParser.FromText(title) is not { } ticket)
            return null;

        var marker = $"#{ticket}";
        var subject = RemoveSuffix(title[(title.IndexOf(marker, StringComparison.Ordinal) + marker.Length)..], " - Repos").Trim(' ', ':', '-');
        return string.IsNullOrWhiteSpace(subject) ? null : (ticket, subject);
    }

    private static string RemoveSuffix(string text, string suffix) =>
        text.EndsWith(suffix, StringComparison.Ordinal) ? text[..^suffix.Length] : text;
}

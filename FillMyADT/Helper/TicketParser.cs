using System.Text.RegularExpressions;

namespace FillMyADT.Helper;

/// <summary>
/// Ticket number parsing and formatting. Ticket numbers are handled without '#';
/// it is only added for display (<see cref="Format"/>).
/// </summary>
public static class TicketParser
{
    // #12345 (exactly 5 digits) in commit messages, branch names and page titles; group 1 captures the digits
    private static readonly Regex TicketPattern = new(@"#(\d{5})(?!\d)", RegexOptions.Compiled);

    // Redmine issue URLs, e.g. https://redmine.mp2.at/issues/12345.
    // TFS URLs are intentionally not parsed: their numbers are internal TFS identifiers, not ticket numbers.
    private static readonly Regex RedmineIssueUrlPattern =
        new(@"redmine\.mp2\.at/issues/(\d+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The first <c>#12345</c> (exactly 5 digits) in a commit message, branch name or page title; null if none
    /// </summary>
    public static string? FromText(string? text) =>
        text != null && TicketPattern.Match(text) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>
    /// The ticket number of a Redmine issue URL; null for any other URL.
    /// TFS ticket numbers are always taken from page titles, not URLs.
    /// </summary>
    public static string? FromBrowserUrl(string? url) =>
        url != null && RedmineIssueUrlPattern.Match(url) is { Success: true } match ? match.Groups[1].Value : null;

    /// <summary>
    /// Bare, non-empty ticket numbers (a leading '#' is removed)
    /// </summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string>? tickets) =>
        tickets == null ? [] : tickets.Select(t => t.Trim().TrimStart('#')).Where(t => t.Length > 0).ToList();

    /// <summary>
    /// Display form "#12345" or "#12345, #42808"; null without tickets
    /// </summary>
    public static string? Format(IReadOnlyList<string> tickets) =>
        tickets.Count == 0 ? null : string.Join(", ", tickets.Select(t => $"#{t}"));

    /// <summary>
    /// Redmine page of a ticket number
    /// </summary>
    public static string RedmineIssueUrl(string ticket) => $"https://redmine.mp2.at/issues/{ticket}";
}

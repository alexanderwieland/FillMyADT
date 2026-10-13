using System.Text.RegularExpressions;

namespace FillMyADT.Services.Git;

/// <summary>
/// Parses git reflog output (<c>git log -g</c> / <c>git reflog</c> with <see cref="Format"/>) and ref names
/// </summary>
internal static class GitReflog
{
    /// <summary>
    /// Format arguments producing "hash|HEAD@{date}|action" lines
    /// </summary>
    public const string Format = "--format=%H|%gd|%gs --date=iso";

    private static readonly Regex DatePattern = new(@"HEAD@\{(.+?)\}", RegexOptions.Compiled);
    private static readonly Regex BranchHeadPattern = new(@"HEAD -> ([^,]+)", RegexOptions.Compiled);
    private static readonly Regex CheckoutPattern = new(@"checkout:\s+moving from .+ to (.+)", RegexOptions.Compiled);
    private static readonly Regex CheckoutSourcePattern = new(@"checkout:\s+moving from (\S+) to ", RegexOptions.Compiled);
    // "rebase (start): checkout <hash>"
    private static readonly Regex RebaseStartPattern =
        new(@"rebase \(start\):\s+checkout\s+([0-9a-f]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    // "rebase (finish): returning to refs/heads/<branch>"
    private static readonly Regex RebaseFinishPattern =
        new(@"rebase \(finish\):\s+returning to refs/heads/(.+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public readonly record struct Entry(string Hash, DateTime Timestamp, string Action);

    /// <summary>
    /// Parsed entries of reflog output, newest first; unparsable lines are skipped
    /// </summary>
    public static IEnumerable<Entry> Parse(string output)
    {
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = line.Split('|');
            if (parts.Length >= 3 && MatchGroup(DatePattern, parts[1]) is { } date && DateTime.TryParse(date, out var timestamp))
                yield return new Entry(parts[0], timestamp, parts[2]);
        }
    }

    /// <summary>
    /// Branch a "checkout: moving from X to Y" action moved to
    /// </summary>
    public static string? CheckoutTarget(string action) => MatchGroup(CheckoutPattern, action);

    /// <summary>
    /// Branch a "checkout: moving from X to Y" action moved away from
    /// </summary>
    public static string? CheckoutSource(string? action) => action is null ? null : MatchGroup(CheckoutSourcePattern, action);

    public static string? RebaseStartHash(string action) => MatchGroup(RebaseStartPattern, action);

    public static string? RebaseFinishBranch(string action) => MatchGroup(RebaseFinishPattern, action);

    /// <summary>
    /// Branch from a <c>%D</c> ref list: the one HEAD points to, else the first ref
    /// </summary>
    public static string? BranchFromRefs(string refs)
    {
        if (string.IsNullOrWhiteSpace(refs))
            return null;

        return MatchGroup(BranchHeadPattern, refs)
            ?? refs.Split(',', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
    }

    /// <summary>
    /// The branch of the newest checkout or finished rebase at or before <paramref name="time"/>
    /// </summary>
    public static string? FindBranchAt(string output, DateTime time) =>
        Parse(output)
            .Where(entry => entry.Timestamp <= time)
            .Select(entry => CheckoutTarget(entry.Action) ?? RebaseFinishBranch(entry.Action))
            .FirstOrDefault(branch => !string.IsNullOrEmpty(branch));

    private static string? MatchGroup(Regex pattern, string text) =>
        pattern.Match(text) is { Success: true } match ? match.Groups[1].Value.Trim() : null;
}

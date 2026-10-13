using FillMyADT.Models.Configuration;
using Serilog;
using System.IO;

namespace FillMyADT.Services.Git;

/// <summary>
/// Determines the repositories to scan and the default repository from the Git configuration
/// </summary>
internal static class GitRepositories
{
    private static readonly ILogger Log = Serilog.Log.ForContext(typeof(GitRepositories));

    /// <summary>
    /// Configured paths plus auto-discovered repositories (subfolders of ScanDirectory, else the repository
    /// around the current directory) plus the default repository. The default repository is the configured
    /// DefaultRepositoryPath, else the first repository.
    /// </summary>
    public static (List<string> Paths, string? DefaultPath) Resolve(GitEventSourceConfig config)
    {
        IEnumerable<string> discovered = !config.AutoDiscoverRepositories ? []
            : !string.IsNullOrWhiteSpace(config.ScanDirectory) ? FindInDirectory(config.ScanDirectory)
            : FindAroundCurrentDirectory() is { } current ? [current] : [];

        var configuredDefault = ResolveDefault(config.DefaultRepositoryPath, config.ScanDirectory);
        var paths = config.RepositoryPaths.Concat(discovered).Distinct().ToList();
        if (configuredDefault != null && !paths.Contains(configuredDefault))
            paths.Add(configuredDefault); // the default repo is always scanned for events too

        var defaultPath = configuredDefault ?? paths.FirstOrDefault();
        if (configuredDefault == null && defaultPath != null)
            Log.Information("GitEventSource: no DefaultRepositoryPath configured or resolved; falling back to first repo '{Name}' for branch lookups",
                Path.GetFileName(defaultPath));
        else if (defaultPath != null)
            Log.Information("GitEventSource: default repository for branch lookups is '{Name}' ({Path})", Path.GetFileName(defaultPath), defaultPath);

        return (paths, defaultPath);
    }

    /// <summary>
    /// The configured DefaultRepositoryPath as absolute path; it may also be a folder name under ScanDirectory
    /// </summary>
    private static string? ResolveDefault(string? configured, string? scanDirectory)
    {
        if (string.IsNullOrWhiteSpace(configured))
            return null;

        if (Path.IsPathRooted(configured) && Directory.Exists(configured))
            return configured;

        if (!string.IsNullOrWhiteSpace(scanDirectory) && Path.Combine(scanDirectory, configured) is var candidate && Directory.Exists(candidate))
            return candidate;

        Log.Warning("GitEventSource: DefaultRepositoryPath '{Configured}' could not be resolved " +
            "(not an absolute path and not found under ScanDirectory '{ScanDir}')", configured, scanDirectory ?? "(not set)");
        return null;
    }

    private static List<string> FindInDirectory(string scanDirectory)
    {
        try
        {
            if (Directory.Exists(scanDirectory))
                return Directory.GetDirectories(scanDirectory).Where(dir => Directory.Exists(Path.Combine(dir, ".git"))).ToList();

            Log.Warning("Scan directory does not exist: {Path}", scanDirectory);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Error scanning directory for repositories: {Path}", scanDirectory);
        }
        return [];
    }

    private static string? FindAroundCurrentDirectory()
    {
        for (var dir = new DirectoryInfo(Environment.CurrentDirectory); dir != null; dir = dir.Parent)
        {
            if (Directory.Exists(Path.Combine(dir.FullName, ".git")))
                return dir.FullName;
        }
        return null;
    }
}

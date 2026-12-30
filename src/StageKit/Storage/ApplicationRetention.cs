using StageKit.Primitives.System;

namespace StageKit;

/// <summary>
/// Applies retention policies to application logs and crash reports.
/// </summary>
public static class ApplicationRetention
{
    /// <summary>
    /// Gets or sets the default log file retention policy.
    /// </summary>
    public static FileRetentionPolicy LogRetentionPolicy { get; set; } =
        new()
        {
            MaxAge = TimeSpan.FromDays(30),
            MaxFiles = 100,
            SearchPattern = "*",
            Recursive = true,
        };

    /// <summary>
    /// Applies <see cref="LogRetentionPolicy"/> to <see cref="ApplicationKit.LogsPath"/>.
    /// </summary>
    /// <returns>The retention result.</returns>
    public static FileRetentionResult ApplyLogRetention()
    {
        var crashReportName = string.IsNullOrWhiteSpace(CrashReportsFile.CrashReportsFileName)
            ? nameof(CrashReportsFile) + ".json"
            : CrashReportsFile.CrashReportsFileName;
        var crashReportPath = Path.GetFullPath(
            Path.Combine(CrashReportsFile.CrashReportsDirectoryPath, crashReportName)
        );
        return ApplyFileRetention(ApplicationKit.LogsPath, LogRetentionPolicy, crashReportPath);
    }

    /// <summary>
    /// Applies a file retention policy to a directory.
    /// </summary>
    /// <param name="directoryPath">The directory path.</param>
    /// <param name="policy">The retention policy.</param>
    /// <returns>The retention result.</returns>
    public static FileRetentionResult ApplyFileRetention(
        string directoryPath,
        FileRetentionPolicy policy
    )
    {
        return ApplyFileRetention(directoryPath, policy, null);
    }

    private static FileRetentionResult ApplyFileRetention(
        string directoryPath,
        FileRetentionPolicy policy,
        string? excludedPath
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentNullException.ThrowIfNull(policy);

        if (policy.MaxAge is { } configuredMaxAge && configuredMaxAge < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy.MaxAge),
                policy.MaxAge,
                "Maximum file age must be non-negative."
            );
        }

        if (policy.MaxFiles < 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(policy.MaxFiles),
                policy.MaxFiles,
                "Maximum file count must be non-negative."
            );
        }

        var result = new FileRetentionResult();
        if (!Directory.Exists(directoryPath))
        {
            return result;
        }

        var directoryInfo = new DirectoryInfo(Path.GetFullPath(directoryPath));
        if (directoryInfo.Attributes.HasFlag(FileAttributes.ReparsePoint))
        {
            return result;
        }

        var enumerationOptions = new EnumerationOptions
        {
            RecurseSubdirectories = policy.Recursive,
            AttributesToSkip =
                FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
        };
        var files = Directory
            .EnumerateFiles(directoryInfo.FullName, policy.SearchPattern, enumerationOptions)
            .Select(path => new FileInfo(path))
            .Where(file =>
                file.Exists
                && !string.Equals(file.FullName, excludedPath, HostSystem.HostStringComparison)
            )
            .OrderByDescending(file => file.LastWriteTimeUtc)
            .ToList();

        if (policy.MaxAge is { } maxAge)
        {
            var deleteBeforeUtc = DateTime.UtcNow - maxAge;
            var retainedFiles = new List<FileInfo>(files.Count);
            foreach (var file in files)
            {
                if (file.LastWriteTimeUtc < deleteBeforeUtc)
                {
                    TryDelete(file.FullName, result);
                }
                else
                {
                    retainedFiles.Add(file);
                }
            }

            files = retainedFiles;
        }

        if (policy.MaxFiles > 0)
        {
            foreach (var file in files.Skip(policy.MaxFiles))
            {
                TryDelete(file.FullName, result);
            }
        }

        return result;
    }

    /// <summary>
    /// Applies count and age retention to the crash report file.
    /// </summary>
    /// <param name="maxCrashReports">The maximum number of crash reports to retain. Uses <see cref="CrashReportsFile.MaxCrashReports"/> when omitted or less than 1.</param>
    /// <param name="maxAge">The maximum crash report age.</param>
    /// <returns>The number of crash reports removed.</returns>
    public static int ApplyCrashReportRetention(int maxCrashReports = 0, TimeSpan? maxAge = null)
    {
        return CrashReportsFile.Instance.ApplyRetention(maxCrashReports, maxAge);
    }

    private static void TryDelete(string filePath, FileRetentionResult result)
    {
        try
        {
            File.Delete(filePath);
            result.AddDeleted(filePath);
        }
        catch
        {
            result.AddFailed(filePath);
        }
    }
}

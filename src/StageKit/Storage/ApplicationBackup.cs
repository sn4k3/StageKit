using System.IO.Compression;
using StageKit.Primitives;

namespace StageKit;

/// <summary>
/// Creates and restores zip backups for an application profile directory.
/// </summary>
public static class ApplicationBackup
{
    /// <summary>
    /// Creates a zip backup of the configured application profile directory.
    /// </summary>
    /// <param name="options">Optional backup configuration.</param>
    /// <returns>The created backup file path.</returns>
    public static string Create(ApplicationBackupOptions? options = null)
    {
        options ??= new ApplicationBackupOptions();

        var sourceDirectoryPath = Path.GetFullPath(options.SourceDirectoryPath);
        var destinationFilePath = Path.GetFullPath(options.DestinationFilePath ?? CreateDefaultBackupPath());
        var backupsDirectoryPath = Path.GetFullPath(ApplicationKit.BackupsPath);
        var encryption = options.CreateArchiveEncryption();

        if (!Directory.Exists(sourceDirectoryPath))
        {
            Directory.CreateDirectory(sourceDirectoryPath);
        }

        SafeFile.Write(destinationFilePath, stream =>
        {
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create, true);
            AddDirectoryToArchive(
                archive,
                sourceDirectoryPath,
                sourceDirectoryPath,
                filePath =>
                {
                    var fullFilePath = Path.GetFullPath(filePath);
                    if (StringComparer.OrdinalIgnoreCase.Equals(fullFilePath, destinationFilePath))
                    {
                        return false;
                    }

                    if (SafeFile.IsTemporaryPathFor(fullFilePath, destinationFilePath))
                    {
                        return false;
                    }

                    return options.IncludeBackupsDirectory
                           || !PathUtilities.IsSubPathOf(fullFilePath, backupsDirectoryPath);
                },
                encryption: encryption);
        });

        return destinationFilePath;
    }

    /// <summary>
    /// Creates a zip backup of the configured application profile directory asynchronously.
    /// </summary>
    /// <param name="options">Optional backup configuration.</param>
    /// <param name="cancellationToken">A token that can cancel the backup before the destination is replaced.</param>
    /// <returns>The created backup file path.</returns>
    public static async Task<string> CreateAsync(
        ApplicationBackupOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        options ??= new ApplicationBackupOptions();

        var sourceDirectoryPath = Path.GetFullPath(options.SourceDirectoryPath);
        var destinationFilePath = Path.GetFullPath(options.DestinationFilePath ?? CreateDefaultBackupPath());
        var backupsDirectoryPath = Path.GetFullPath(ApplicationKit.BackupsPath);
        var encryption = options.CreateArchiveEncryption();

        if (!Directory.Exists(sourceDirectoryPath))
        {
            Directory.CreateDirectory(sourceDirectoryPath);
        }

        await SafeFile.WriteAsync(
            destinationFilePath,
            async (stream, token) =>
            {
#if NET10_0_OR_GREATER
                await using var archive = new ZipArchive(stream, ZipArchiveMode.Create, true);
#else
                using var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true);
#endif
                await AddDirectoryToArchiveAsync(
                    archive,
                    sourceDirectoryPath,
                    sourceDirectoryPath,
                    filePath =>
                    {
                        var fullFilePath = Path.GetFullPath(filePath);
                        if (StringComparer.OrdinalIgnoreCase.Equals(fullFilePath, destinationFilePath))
                        {
                            return false;
                        }

                        if (SafeFile.IsTemporaryPathFor(fullFilePath, destinationFilePath))
                        {
                            return false;
                        }

                        return options.IncludeBackupsDirectory
                               || !PathUtilities.IsSubPathOf(fullFilePath, backupsDirectoryPath);
                    },
                    cancellationToken: token,
                    encryption: encryption).ConfigureAwait(false);
            },
            cancellationToken).ConfigureAwait(false);

        return destinationFilePath;
    }

    /// <summary>
    /// Restores a zip backup into the configured application profile directory.
    /// </summary>
    /// <param name="backupFilePath">The backup zip file path.</param>
    /// <param name="destinationDirectoryPath">The restore target directory. Defaults to <see cref="ApplicationKit.ProfilePath"/>.</param>
    /// <param name="overwrite">Whether existing files are overwritten.</param>
    public static void Restore(string backupFilePath, string? destinationDirectoryPath = null, bool overwrite = true)
    {
        RestoreCore(backupFilePath, default, destinationDirectoryPath, overwrite);
    }

#if NET11_0_OR_GREATER
    /// <summary>
    /// Restores a password-protected zip backup into the configured application profile directory.
    /// </summary>
    /// <param name="backupFilePath">The backup zip file path.</param>
    /// <param name="password">The password the backup was created with. Unencrypted entries are restored as well.</param>
    /// <param name="destinationDirectoryPath">The restore target directory. Defaults to <see cref="ApplicationKit.ProfilePath"/>.</param>
    /// <param name="overwrite">Whether existing files are overwritten.</param>
    /// <exception cref="InvalidDataException">The password does not match an encrypted entry.</exception>
    /// <remarks>Available on .NET 11 or later.</remarks>
    public static void Restore(
        string backupFilePath,
        ReadOnlyMemory<char> password,
        string? destinationDirectoryPath = null,
        bool overwrite = true)
    {
        RestoreCore(backupFilePath, password, destinationDirectoryPath, overwrite);
    }
#endif

    private static void RestoreCore(
        string backupFilePath,
        ReadOnlyMemory<char> password,
        string? destinationDirectoryPath,
        bool overwrite)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupFilePath);

        var destinationRoot = Path.GetFullPath(destinationDirectoryPath ?? ApplicationKit.ProfilePath);
        Directory.CreateDirectory(destinationRoot);

        using var archive = ZipFile.OpenRead(backupFilePath);
        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;

            var destinationPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
            if (!PathUtilities.IsSubPathOf(destinationPath, destinationRoot))
            {
                throw new InvalidOperationException(
                    $"Backup entry escapes the destination directory: {entry.FullName}");
            }

            if (!overwrite && File.Exists(destinationPath))
            {
                continue;
            }

            var directoryPath = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(directoryPath))
            {
                Directory.CreateDirectory(directoryPath);
            }

#if NET11_0_OR_GREATER
            using var entryStream = password.IsEmpty ? entry.Open() : entry.Open(password.Span);
#else
            using var entryStream = entry.Open();
#endif
            SafeFile.Write(destinationPath, entryStream.CopyTo);
        }
    }

    /// <summary>
    /// Restores a zip backup into the configured application profile directory asynchronously.
    /// </summary>
    /// <param name="backupFilePath">The backup zip file path.</param>
    /// <param name="destinationDirectoryPath">The restore target directory. Defaults to <see cref="ApplicationKit.ProfilePath"/>.</param>
    /// <param name="overwrite">Whether existing files are overwritten.</param>
    /// <param name="cancellationToken">A token that can cancel the restore before the current destination file is replaced.</param>
    /// <returns>A task that represents the asynchronous restore operation.</returns>
    public static Task RestoreAsync(
        string backupFilePath,
        string? destinationDirectoryPath = null,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        return RestoreCoreAsync(backupFilePath, default, destinationDirectoryPath, overwrite, cancellationToken);
    }

#if NET11_0_OR_GREATER
    /// <summary>
    /// Restores a password-protected zip backup into the configured application profile directory asynchronously.
    /// </summary>
    /// <param name="backupFilePath">The backup zip file path.</param>
    /// <param name="password">The password the backup was created with. Unencrypted entries are restored as well.</param>
    /// <param name="destinationDirectoryPath">The restore target directory. Defaults to <see cref="ApplicationKit.ProfilePath"/>.</param>
    /// <param name="overwrite">Whether existing files are overwritten.</param>
    /// <param name="cancellationToken">A token that can cancel the restore before the current destination file is replaced.</param>
    /// <returns>A task that represents the asynchronous restore operation.</returns>
    /// <exception cref="InvalidDataException">The password does not match an encrypted entry.</exception>
    /// <remarks>Available on .NET 11 or later.</remarks>
    public static Task RestoreAsync(
        string backupFilePath,
        ReadOnlyMemory<char> password,
        string? destinationDirectoryPath = null,
        bool overwrite = true,
        CancellationToken cancellationToken = default)
    {
        return RestoreCoreAsync(backupFilePath, password, destinationDirectoryPath, overwrite, cancellationToken);
    }
#endif

    private static async Task RestoreCoreAsync(
        string backupFilePath,
        ReadOnlyMemory<char> password,
        string? destinationDirectoryPath,
        bool overwrite,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(backupFilePath);

        var destinationRoot = Path.GetFullPath(destinationDirectoryPath ?? ApplicationKit.ProfilePath);
        Directory.CreateDirectory(destinationRoot);

#if NET10_0_OR_GREATER
        await using var archive = await ZipFile.OpenReadAsync(backupFilePath, cancellationToken);
#else
        using var archive = ZipFile.OpenRead(backupFilePath);
#endif
        foreach (var entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(entry.Name)) continue;

            var destinationPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
            if (!PathUtilities.IsSubPathOf(destinationPath, destinationRoot))
            {
                throw new InvalidOperationException(
                    $"Backup entry escapes the destination directory: {entry.FullName}");
            }

            if (!overwrite && File.Exists(destinationPath))
            {
                continue;
            }

            var directoryPath = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(directoryPath))
            {
                Directory.CreateDirectory(directoryPath);
            }

#if NET11_0_OR_GREATER
            await using var entryStream = password.IsEmpty
                ? await entry.OpenAsync(cancellationToken)
                : await entry.OpenAsync(password.Span, cancellationToken);
#elif NET10_0_OR_GREATER
            await using var entryStream = await entry.OpenAsync(cancellationToken);
#else
            using var entryStream = entry.Open();
#endif
            await SafeFile.WriteAsync(
                destinationPath,
                async (stream, token) => await entryStream.CopyToAsync(stream, token).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds a directory and its subdirectories to a zip archive, preserving relative paths. Optionally filters files and adds an entry prefix.
    /// </summary>
    /// <param name="archive">The zip archive to add the directory to.</param>
    /// <param name="rootDirectoryPath">The root directory path for calculating relative paths.</param>
    /// <param name="directoryPath">The directory path to add to the archive.</param>
    /// <param name="includeFile">An optional function to filter which files to include.</param>
    /// <param name="entryPrefix">An optional prefix to add to each entry in the archive.</param>
    /// <param name="encryption">How entries are encrypted; the default creates unencrypted entries.</param>
    internal static void AddDirectoryToArchive(
        ZipArchive archive,
        string rootDirectoryPath,
        string directoryPath,
        Func<string, bool>? includeFile = null,
        string? entryPrefix = null,
        ArchiveEncryption encryption = default)
    {
        if (!Directory.Exists(directoryPath)) return;

        foreach (var filePath in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            if (includeFile?.Invoke(filePath) == false)
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(rootDirectoryPath, filePath);
            var entryName = string.IsNullOrWhiteSpace(entryPrefix)
                ? relativePath
                : Path.Combine(entryPrefix, relativePath);
            AddFileToArchive(archive, filePath, PathUtilities.NormalizeArchiveEntryName(entryName), encryption);
        }
    }

    /// <summary>
    /// Adds a file to an archive, preserving its last write time.
    /// </summary>
    /// <param name="archive">The archive that receives the entry.</param>
    /// <param name="filePath">The source file path.</param>
    /// <param name="entryName">The normalized archive entry name.</param>
    /// <param name="encryption">The entry encryption settings.</param>
    /// <remarks>
    /// The source is opened with <see cref="FileShare.ReadWrite"/> because
    /// <see cref="ZipFileExtensions.CreateEntryFromFile(ZipArchive, string, string)"/> cannot read files another handle
    /// still writes to on Windows, such as active logs.
    /// </remarks>
    internal static void AddFileToArchive(
        ZipArchive archive,
        string filePath,
        string entryName,
        ArchiveEncryption encryption = default)
    {
        using var fileStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            4096,
            FileOptions.SequentialScan);
        var entry = encryption.CreateEntry(archive, entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = GetArchiveEntryTimestamp(filePath);
        SetArchiveEntryUnixMode(entry, fileStream);

        using var entryStream = entry.Open();
        fileStream.CopyTo(entryStream);
    }

    internal static async Task AddDirectoryToArchiveAsync(
        ZipArchive archive,
        string rootDirectoryPath,
        string directoryPath,
        Func<string, bool>? includeFile = null,
        string? entryPrefix = null,
        CancellationToken cancellationToken = default,
        ArchiveEncryption encryption = default)
    {
        if (!Directory.Exists(directoryPath)) return;

        foreach (var filePath in Directory.EnumerateFiles(directoryPath, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (includeFile?.Invoke(filePath) == false)
            {
                continue;
            }

            var relativePath = Path.GetRelativePath(rootDirectoryPath, filePath);
            var entryName = string.IsNullOrWhiteSpace(entryPrefix)
                ? relativePath
                : Path.Combine(entryPrefix, relativePath);
            await AddFileToArchiveAsync(
                archive,
                filePath,
                PathUtilities.NormalizeArchiveEntryName(entryName),
                cancellationToken,
                encryption).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds a single file to a zip archive entry by streaming its contents, which is more efficient for large files than using ZipArchive.CreateEntryFromFile. The entry name is normalized to use forward slashes.
    /// </summary>
    /// <remarks>
    /// The file is opened with <see cref="FileShare.ReadWrite"/> so files that are still being written, such as active
    /// logs, can be archived. The entry keeps the file's last write time, like <c>CreateEntryFromFile</c>.
    /// </remarks>
    /// <param name="archive">The zip archive to add the file to.</param>
    /// <param name="filePath">The path of the file to add.</param>
    /// <param name="entryName">The name of the entry in the zip archive.</param>
    /// <param name="cancellationToken">A token to monitor for cancellation requests.</param>
    /// <param name="encryption">How the entry is encrypted; the default creates an unencrypted entry.</param>
    /// <returns>A task that represents the asynchronous operation.</returns>
    internal static async Task AddFileToArchiveAsync(
        ZipArchive archive,
        string filePath,
        string entryName,
        CancellationToken cancellationToken = default,
        ArchiveEncryption encryption = default)
    {
        await using var fileStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var entry = encryption.CreateEntry(archive, entryName, CompressionLevel.Optimal);
        entry.LastWriteTime = GetArchiveEntryTimestamp(filePath);
        SetArchiveEntryUnixMode(entry, fileStream);
#if NET10_0_OR_GREATER
        await using var entryStream = await entry.OpenAsync(cancellationToken);
#else
        using var entryStream = entry.Open();
#endif
        await fileStream.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets a file's last write time clamped to the range a zip entry can store (1980-01-01 to 2107-12-31).
    /// </summary>
    /// <summary>
    /// Records the source file's Unix mode in the upper 16 bits of the entry attributes, so extraction restores it.
    /// </summary>
    private static void SetArchiveEntryUnixMode(ZipArchiveEntry entry, FileStream source)
    {
        if (OperatingSystem.IsWindows()) return;

        const int regularFileType = 0x8000;
        var mode = regularFileType | (int)File.GetUnixFileMode(source.SafeFileHandle);
        entry.ExternalAttributes = (entry.ExternalAttributes & 0xFFFF) | (mode << 16);
    }

    private static DateTimeOffset GetArchiveEntryTimestamp(string filePath)
    {
        var minimum = new DateTime(1980, 1, 1, 0, 0, 0, DateTimeKind.Local);
        var maximum = new DateTime(2107, 12, 31, 23, 59, 58, DateTimeKind.Local);
        var lastWriteTime = File.GetLastWriteTime(filePath);

        if (lastWriteTime < minimum) lastWriteTime = minimum;
        if (lastWriteTime > maximum) lastWriteTime = maximum;

        return new DateTimeOffset(lastWriteTime);
    }

    /// <summary>
    /// Determines whether a given path is a subpath of a specified root path, accounting for relative paths and directory traversal. Both paths are normalized to absolute form before comparison.
    /// </summary>
    /// <param name="path">The path to check.</param>
    /// <param name="rootPath">The root path to compare against.</param>
    /// <returns>True if the path is a subpath of the root path; otherwise, false.</returns>
    internal static bool IsSubPathOf(string path, string rootPath)
    {
        return PathUtilities.IsSubPathOf(path, rootPath);
    }

    /// <summary>
    /// Normalizes a zip archive entry name by replacing directory separators with forward slashes, as required by the zip format.
    /// </summary>
    /// <param name="entryName">The entry name to normalize.</param>
    /// <returns>The normalized entry name.</returns>
    internal static string NormalizeEntryName(string entryName)
    {
        return PathUtilities.NormalizeArchiveEntryName(entryName);
    }

    /// <summary>
    /// Creates a default backup file path with a timestamped file name under the application backups directory.
    /// </summary>
    /// <returns>The default backup file path.</returns>
    private static string CreateDefaultBackupPath()
    {
        var fileName =
            $"{ApplicationKit.ApplicationName}-backup-{DateTimeOffset.UtcNow:yyyyMMddHHmmssfff}.zip";
        return Path.Combine(ApplicationKit.BackupsPath, fileName);
    }
}
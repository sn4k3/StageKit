#if NET11_0_OR_GREATER
using System.IO.Compression;
#endif

namespace StageKit;

/// <summary>
/// Configures application profile backup creation.
/// </summary>
public sealed class ApplicationBackupOptions
{
    /// <summary>
    /// Gets or sets the source directory to back up. Defaults to <see cref="ApplicationKit.ProfilePath"/>.
    /// </summary>
    public string SourceDirectoryPath { get; set; } = ApplicationKit.ProfilePath;

    /// <summary>
    /// Gets or sets the destination zip file path. Defaults to a timestamped file under <see cref="ApplicationKit.BackupsPath"/>.
    /// </summary>
    public string? DestinationFilePath { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether files under <see cref="ApplicationKit.BackupsPath"/> are included.
    /// </summary>
    public bool IncludeBackupsDirectory { get; set; }

#if NET11_0_OR_GREATER
    /// <summary>
    /// Gets or sets the password used to encrypt every backup entry. Empty (the default) creates an unencrypted backup.
    /// </summary>
    /// <remarks>
    /// Available on .NET 11 or later. Restore an encrypted backup with the
    /// <see cref="ApplicationBackup.Restore(string, ReadOnlyMemory{char}, string?, bool)"/> overloads.
    /// </remarks>
    public ReadOnlyMemory<char> Password { get; set; }

    /// <summary>
    /// Gets or sets the encryption method used when <see cref="Password"/> is set. Defaults to
    /// <see cref="ZipEncryptionMethod.Aes256"/>.
    /// </summary>
    public ZipEncryptionMethod EncryptionMethod { get; set; } = ZipEncryptionMethod.Aes256;
#endif

    internal ArchiveEncryption CreateArchiveEncryption()
    {
#if NET11_0_OR_GREATER
        return ArchiveEncryption.Create(Password, EncryptionMethod);
#else
        return default;
#endif
    }
}

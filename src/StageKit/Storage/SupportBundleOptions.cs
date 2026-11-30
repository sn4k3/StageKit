#if NET11_0_OR_GREATER
using System.IO.Compression;
#endif

namespace StageKit;

/// <summary>
/// Configures support bundle export.
/// </summary>
public sealed class SupportBundleOptions
{
    /// <summary>
    /// Gets or sets the destination zip file path. Defaults to a timestamped file under <see cref="ApplicationKit.BackupsPath"/>.
    /// </summary>
    public string? DestinationFilePath { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether config files are included.
    /// </summary>
    public bool IncludeConfigs { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether log files are included.
    /// </summary>
    public bool IncludeLogs { get; set; } = true;

    /// <summary>
    /// Gets or sets a value indicating whether the crash report file is included.
    /// </summary>
    public bool IncludeCrashReports { get; set; } = true;

    /// <summary>
    /// Gets additional files to include in the support bundle.
    /// </summary>
    public IList<string> AdditionalFilePaths { get; } = [];

    /// <summary>
    /// Gets or sets optional caller-supplied notes written into the support bundle manifest.
    /// </summary>
    public string? Notes { get; set; }

#if NET11_0_OR_GREATER
    /// <summary>
    /// Gets or sets the password used to encrypt every bundle entry, including the manifest. Empty (the default)
    /// creates an unencrypted bundle.
    /// </summary>
    /// <remarks>Available on .NET 11 or later.</remarks>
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

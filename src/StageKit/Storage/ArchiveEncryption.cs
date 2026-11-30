using System.IO.Compression;

namespace StageKit;

/// <summary>
/// Describes how zip entries are encrypted when archives are created. The default value creates unencrypted entries
/// on every target framework; encryption is available on .NET 11 or later.
/// </summary>
internal readonly struct ArchiveEncryption
{
#if NET11_0_OR_GREATER
    private ArchiveEncryption(ReadOnlyMemory<char> password, ZipEncryptionMethod method)
    {
        Password = password;
        Method = method;
    }

    /// <summary>
    /// Gets the password used to encrypt entries; empty when encryption is disabled.
    /// </summary>
    public ReadOnlyMemory<char> Password { get; }

    /// <summary>
    /// Gets the encryption method used when <see cref="Password"/> is set.
    /// </summary>
    public ZipEncryptionMethod Method { get; }

    /// <summary>
    /// Gets a value indicating whether entries are encrypted.
    /// </summary>
    public bool IsEnabled => !Password.IsEmpty;

    /// <summary>
    /// Creates the encryption settings, validating that a usable method accompanies a password.
    /// </summary>
    /// <param name="password">The password; empty to disable encryption.</param>
    /// <param name="method">The encryption method used when <paramref name="password"/> is set.</param>
    /// <returns>The encryption settings.</returns>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="password"/> is set and <paramref name="method"/> is <see cref="ZipEncryptionMethod.None"/> or
    /// <see cref="ZipEncryptionMethod.Unknown"/>.
    /// </exception>
    public static ArchiveEncryption Create(ReadOnlyMemory<char> password, ZipEncryptionMethod method)
    {
        if (!password.IsEmpty && method is ZipEncryptionMethod.None or ZipEncryptionMethod.Unknown)
        {
            throw new ArgumentOutOfRangeException(
                nameof(method),
                method,
                "An encryption method is required when a password is set.");
        }

        return new ArchiveEncryption(password, method);
    }
#endif

    /// <summary>
    /// Creates an archive entry, encrypting it when encryption is enabled.
    /// </summary>
    public ZipArchiveEntry CreateEntry(ZipArchive archive, string entryName, CompressionLevel compressionLevel)
    {
#if NET11_0_OR_GREATER
        if (IsEnabled)
        {
            return archive.CreateEntry(entryName, compressionLevel, Password.Span, Method);
        }
#endif

        return archive.CreateEntry(entryName, compressionLevel);
    }

    /// <summary>
    /// Creates an archive entry from a file, encrypting it when encryption is enabled.
    /// </summary>
    public ZipArchiveEntry CreateEntryFromFile(
        ZipArchive archive,
        string filePath,
        string entryName,
        CompressionLevel compressionLevel)
    {
#if NET11_0_OR_GREATER
        if (IsEnabled)
        {
            return archive.CreateEntryFromFile(filePath, entryName, compressionLevel, Password.Span, Method);
        }
#endif

        return archive.CreateEntryFromFile(filePath, entryName, compressionLevel);
    }
}

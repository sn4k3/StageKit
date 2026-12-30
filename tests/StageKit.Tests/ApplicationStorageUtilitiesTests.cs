using System.IO.Compression;
using StageKit.Primitives;

namespace StageKit.Tests;

public sealed class ApplicationStorageUtilitiesTests
{
    [Fact]
    public void SafeFile_WriteAllText_ReplacesExistingFile()
    {
        var directoryPath = CreateTempDirectory();
        var filePath = Path.Combine(directoryPath, "settings.json");
        File.WriteAllText(filePath, "old");

        SafeFile.WriteAllText(filePath, "new");

        Assert.Equal("new", File.ReadAllText(filePath));
        Assert.Empty(Directory.GetFiles(directoryPath, "*.tmp.*"));
    }

    [Fact]
    public async Task SafeFile_Replacement_PreservesUnixFileMode()
    {
        if (OperatingSystem.IsWindows()) return;

        const UnixFileMode privateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        // Group write is normally removed by the umask, so it proves the mode is applied exactly.
        const UnixFileMode sharedMode = privateMode | UnixFileMode.GroupRead | UnixFileMode.GroupWrite;
        var path = Path.Combine(CreateTempDirectory(), "secret.txt");

        foreach (var mode in new[] { privateMode, sharedMode })
        {
            await File.WriteAllTextAsync(path, "old", TestContext.Current.CancellationToken);
            File.SetUnixFileMode(path, mode);

            SafeFile.WriteAllText(path, "sync");
            Assert.Equal(mode, File.GetUnixFileMode(path));

            await SafeFile.WriteAllTextAsync(path, "async", cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(mode, File.GetUnixFileMode(path));

            using (var stream = new SafeFileStream(path))
            {
                stream.WriteByte(1);
            }

            Assert.Equal(mode, File.GetUnixFileMode(path));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationBackup_Create_IncludesFilesOpenForWriting(bool useAsync)
    {
        var sourcePath = CreateTempDirectory();
        var restorePath = CreateTempDirectory();
        var backupPath = Path.Combine(CreateTempDirectory(), "backup.zip");
        var logPath = Path.Combine(sourcePath, "app.log");
        var cancellationToken = TestContext.Current.CancellationToken;

        await using (var log = new FileStream(logPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            log.Write("active log"u8);
            log.Flush();
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(logPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            var options = new ApplicationBackupOptions
            {
                SourceDirectoryPath = sourcePath,
                DestinationFilePath = backupPath
            };
            if (useAsync)
                await ApplicationBackup.CreateAsync(options, cancellationToken);
            else
                ApplicationBackup.Create(options);
        }

        await ZipFile.ExtractToDirectoryAsync(backupPath, restorePath, cancellationToken);
        var restoredPath = Assert.Single(Directory.GetFiles(restorePath, "app.log", SearchOption.AllDirectories));
        Assert.Equal("active log", await File.ReadAllTextAsync(restoredPath, cancellationToken));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(restoredPath));
        }
    }

    [Fact]
    public async Task SafeFile_WriteAllTextAsync_ReplacesExistingFile()
    {
        var directoryPath = CreateTempDirectory();
        var filePath = Path.Combine(directoryPath, "settings.json");
        await File.WriteAllTextAsync(filePath, "old", TestContext.Current.CancellationToken);

        await SafeFile.WriteAllTextAsync(filePath, "new", cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("new", await File.ReadAllTextAsync(filePath, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(directoryPath, "*.tmp.*"));
    }

    [Fact]
    public async Task SafeFile_WriteAsync_WhenCanceled_PreservesExistingFile()
    {
        var directoryPath = CreateTempDirectory();
        var filePath = Path.Combine(directoryPath, "settings.json");
        await File.WriteAllTextAsync(filePath, "old", TestContext.Current.CancellationToken);
        using var cancellationTokenSource = new CancellationTokenSource();

        var exception = await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await SafeFile.WriteAsync(
                filePath,
                async (stream, token) =>
                {
                    await stream.WriteAsync("new"u8.ToArray(), TestContext.Current.CancellationToken);
                    await cancellationTokenSource.CancelAsync();
                    token.ThrowIfCancellationRequested();
                },
                cancellationTokenSource.Token));

        Assert.Equal(cancellationTokenSource.Token, exception.CancellationToken);
        Assert.Equal("old", await File.ReadAllTextAsync(filePath, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(directoryPath, "*.tmp.*"));
    }

    [Fact]
    public void ApplicationBackup_CreateAndRestore_RestoresFiles()
    {
        var sourcePath = CreateTempDirectory();
        var restorePath = CreateTempDirectory();
        var backupPath = Path.Combine(CreateTempDirectory(), "backup.zip");
        Directory.CreateDirectory(Path.Combine(sourcePath, "configs"));
        File.WriteAllText(Path.Combine(sourcePath, "configs", "app.json"), "value");

        var createdPath = ApplicationBackup.Create(new ApplicationBackupOptions
        {
            SourceDirectoryPath = sourcePath,
            DestinationFilePath = backupPath,
        });

        ApplicationBackup.Restore(createdPath, restorePath);

        Assert.True(File.Exists(Path.Combine(restorePath, "configs", "app.json")));
        Assert.Equal("value", File.ReadAllText(Path.Combine(restorePath, "configs", "app.json")));
    }

    [Fact]
    public async Task ApplicationBackup_CreateAndRestoreAsync_RestoresFiles()
    {
        var sourcePath = CreateTempDirectory();
        var restorePath = CreateTempDirectory();
        var backupPath = Path.Combine(CreateTempDirectory(), "backup.zip");
        Directory.CreateDirectory(Path.Combine(sourcePath, "configs"));
        await File.WriteAllTextAsync(
            Path.Combine(sourcePath, "configs", "app.json"),
            "value",
            TestContext.Current.CancellationToken);

        var createdPath = await ApplicationBackup.CreateAsync(
            new ApplicationBackupOptions
            {
                SourceDirectoryPath = sourcePath,
                DestinationFilePath = backupPath,
            },
            TestContext.Current.CancellationToken);

        await ApplicationBackup.RestoreAsync(
            createdPath,
            restorePath,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.True(File.Exists(Path.Combine(restorePath, "configs", "app.json")));
        Assert.Equal("value", await File.ReadAllTextAsync(
            Path.Combine(restorePath, "configs", "app.json"),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ApplicationBackup_CreateAsync_PreservesFileLastWriteTime()
    {
        var sourcePath = CreateTempDirectory();
        var backupPath = Path.Combine(CreateTempDirectory(), "backup.zip");
        var filePath = Path.Combine(sourcePath, "app.json");
        await File.WriteAllTextAsync(filePath, "value", TestContext.Current.CancellationToken);
        var lastWriteTime = new DateTime(2020, 5, 17, 10, 30, 0, DateTimeKind.Local);
        File.SetLastWriteTime(filePath, lastWriteTime);

        var createdPath = await ApplicationBackup.CreateAsync(
            new ApplicationBackupOptions { SourceDirectoryPath = sourcePath, DestinationFilePath = backupPath },
            TestContext.Current.CancellationToken);

        using var archive = ZipFile.OpenRead(createdPath);
        var entry = Assert.Single(archive.Entries);
        // Zip timestamps have a two-second resolution.
        Assert.Equal(lastWriteTime, entry.LastWriteTime.LocalDateTime, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void ApplicationBackup_CreateAndRestore_WithPassword_EncryptsEntries()
    {
        var sourcePath = CreateTempDirectory();
        var restorePath = CreateTempDirectory();
        var backupPath = Path.Combine(CreateTempDirectory(), "backup.zip");
        File.WriteAllText(Path.Combine(sourcePath, "app.json"), "value");

        var createdPath = ApplicationBackup.Create(new ApplicationBackupOptions
        {
            SourceDirectoryPath = sourcePath,
            DestinationFilePath = backupPath,
            Password = "secret".AsMemory(),
        });

        using (var archive = ZipFile.OpenRead(createdPath))
        {
            Assert.All(archive.Entries, entry => Assert.Equal(ZipEncryptionMethod.Aes256, entry.EncryptionMethod));
        }

        Assert.Throws<InvalidDataException>(() => ApplicationBackup.Restore(createdPath, restorePath));
        Assert.Throws<InvalidDataException>(() =>
            ApplicationBackup.Restore(createdPath, "wrong".AsMemory(), restorePath));

        ApplicationBackup.Restore(createdPath, "secret".AsMemory(), restorePath);

        Assert.Equal("value", File.ReadAllText(Path.Combine(restorePath, "app.json")));
    }

    [Fact]
    public async Task ApplicationBackup_CreateAndRestoreAsync_WithPassword_EncryptsEntries()
    {
        var sourcePath = CreateTempDirectory();
        var restorePath = CreateTempDirectory();
        var backupPath = Path.Combine(CreateTempDirectory(), "backup.zip");
        await File.WriteAllTextAsync(
            Path.Combine(sourcePath, "app.json"),
            "value",
            TestContext.Current.CancellationToken);

        var createdPath = await ApplicationBackup.CreateAsync(
            new ApplicationBackupOptions
            {
                SourceDirectoryPath = sourcePath,
                DestinationFilePath = backupPath,
                Password = "secret".AsMemory(),
                EncryptionMethod = ZipEncryptionMethod.Aes128,
            },
            TestContext.Current.CancellationToken);

        using (var archive = ZipFile.OpenRead(createdPath))
        {
            Assert.All(archive.Entries, entry => Assert.Equal(ZipEncryptionMethod.Aes128, entry.EncryptionMethod));
        }

        await ApplicationBackup.RestoreAsync(
            createdPath,
            "secret".AsMemory(),
            restorePath,
            cancellationToken: TestContext.Current.CancellationToken);

        Assert.Equal("value", await File.ReadAllTextAsync(
            Path.Combine(restorePath, "app.json"),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public void ApplicationBackup_CreateWithoutDestination_UsesUniquePaths()
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var profilePath = CreateTempDirectory();
        var sourcePath = CreateTempDirectory();

        try
        {
            ApplicationKit.ProfilePath = profilePath;
            File.WriteAllText(Path.Combine(sourcePath, "settings.json"), "value");

            var firstPath = ApplicationBackup.Create(new ApplicationBackupOptions
            {
                SourceDirectoryPath = sourcePath,
            });
            var secondPath = ApplicationBackup.Create(new ApplicationBackupOptions
            {
                SourceDirectoryPath = sourcePath,
            });

            Assert.NotEqual(firstPath, secondPath);
            Assert.True(File.Exists(firstPath));
            Assert.True(File.Exists(secondPath));
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
        }
    }

    [Fact]
    public void SupportBundleExporter_ExportWithoutDestination_UsesUniquePaths()
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var profilePath = CreateTempDirectory();

        try
        {
            ApplicationKit.ProfilePath = profilePath;

            var firstPath = SupportBundleExporter.Export();
            var secondPath = SupportBundleExporter.Export();

            Assert.NotEqual(firstPath, secondPath);
            Assert.True(File.Exists(firstPath));
            Assert.True(File.Exists(secondPath));
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
        }
    }

    [Fact]
    public void SupportBundleExporter_Export_IncludesManifestConfigsAndLogs()
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var profilePath = CreateTempDirectory();
        var bundlePath = Path.Combine(CreateTempDirectory(), "support.zip");

        try
        {
            ApplicationKit.ProfilePath = profilePath;
            Directory.CreateDirectory(ApplicationKit.ConfigsPath);
            Directory.CreateDirectory(ApplicationKit.LogsPath);
            File.WriteAllText(Path.Combine(ApplicationKit.ConfigsPath, "settings.json"), "config");
            File.WriteAllText(Path.Combine(ApplicationKit.LogsPath, "app.log"), "log");

            SupportBundleExporter.Export(new SupportBundleOptions
            {
                DestinationFilePath = bundlePath,
                Notes = "test",
            });

            using var archive = ZipFile.OpenRead(bundlePath);
            var manifestEntry = archive.GetEntry("manifest.json");
            Assert.NotNull(manifestEntry);
            using (var manifestStream = manifestEntry.Open())
            using (var reader = new StreamReader(manifestStream))
            {
                var manifest = reader.ReadToEnd();
                Assert.Contains("\"ApplicationName\"", manifest);
                Assert.Contains("\"Notes\": \"test\"", manifest);
            }

            Assert.NotNull(archive.GetEntry("configs/settings.json"));
            Assert.NotNull(archive.GetEntry("logs/app.log"));
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SupportBundleExporter_Export_RespectsCrashReportSelection(bool includeCrashReports)
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var profilePath = CreateTempDirectory();
        var bundlePath = Path.Combine(CreateTempDirectory(), "support.zip");

        try
        {
            ApplicationKit.ProfilePath = profilePath;
            Directory.CreateDirectory(ApplicationKit.LogsPath);
            File.WriteAllText(Path.Combine(ApplicationKit.LogsPath, "app.log"), "log");
            File.WriteAllText(Path.Combine(ApplicationKit.LogsPath, CrashReportsFile.CrashReportsFileName), "reports");

            SupportBundleExporter.Export(new SupportBundleOptions
            {
                DestinationFilePath = bundlePath,
                IncludeConfigs = false,
                IncludeLogs = true,
                IncludeCrashReports = includeCrashReports
            });

            using var archive = ZipFile.OpenRead(bundlePath);
            Assert.NotNull(archive.GetEntry("logs/app.log"));
            Assert.Equal(includeCrashReports,
                archive.GetEntry($"logs/{CrashReportsFile.CrashReportsFileName}") is not null);
            Assert.Null(archive.GetEntry($"crash-reports/{CrashReportsFile.CrashReportsFileName}"));
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
        }
    }

    [Fact]
    public async Task SupportBundleExporter_ExportAsync_IncludesManifestConfigsAndLogs()
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var profilePath = CreateTempDirectory();
        var bundlePath = Path.Combine(CreateTempDirectory(), "support.zip");

        try
        {
            ApplicationKit.ProfilePath = profilePath;
            Directory.CreateDirectory(ApplicationKit.ConfigsPath);
            Directory.CreateDirectory(ApplicationKit.LogsPath);
            await File.WriteAllTextAsync(
                Path.Combine(ApplicationKit.ConfigsPath, "settings.json"),
                "config",
                TestContext.Current.CancellationToken);
            await File.WriteAllTextAsync(
                Path.Combine(ApplicationKit.LogsPath, "app.log"),
                "log",
                TestContext.Current.CancellationToken);

            await SupportBundleExporter.ExportAsync(
                new SupportBundleOptions
                {
                    DestinationFilePath = bundlePath,
                    Notes = "test",
                },
                TestContext.Current.CancellationToken);

            using var archive = ZipFile.OpenRead(bundlePath);
            var manifestEntry = archive.GetEntry("manifest.json");
            Assert.NotNull(manifestEntry);
            using (var manifestStream = manifestEntry.Open())
            using (var reader = new StreamReader(manifestStream))
            {
                var manifest = await reader.ReadToEndAsync(TestContext.Current.CancellationToken);
                Assert.Contains("\"ApplicationName\"", manifest);
                Assert.Contains("\"Notes\": \"test\"", manifest);
            }

            Assert.NotNull(archive.GetEntry("configs/settings.json"));
            Assert.NotNull(archive.GetEntry("logs/app.log"));
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
        }
    }

    [Fact]
    public void SupportBundleExporter_Export_WithPassword_EncryptsEveryEntry()
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var profilePath = CreateTempDirectory();
        var bundlePath = Path.Combine(CreateTempDirectory(), "support.zip");

        try
        {
            ApplicationKit.ProfilePath = profilePath;
            Directory.CreateDirectory(ApplicationKit.LogsPath);
            File.WriteAllText(Path.Combine(ApplicationKit.LogsPath, "app.log"), "log");

            Assert.Throws<ArgumentOutOfRangeException>(() => SupportBundleExporter.Export(new SupportBundleOptions
            {
                DestinationFilePath = bundlePath,
                Password = "secret".AsMemory(),
                EncryptionMethod = ZipEncryptionMethod.None,
            }));

            SupportBundleExporter.Export(new SupportBundleOptions
            {
                DestinationFilePath = bundlePath,
                Password = "secret".AsMemory(),
            });

            using var archive = ZipFile.OpenRead(bundlePath);
            Assert.NotNull(archive.GetEntry("manifest.json"));
            Assert.NotNull(archive.GetEntry("logs/app.log"));
            Assert.All(archive.Entries, entry => Assert.Equal(ZipEncryptionMethod.Aes256, entry.EncryptionMethod));
            using var reader = new StreamReader(archive.GetEntry("logs/app.log")!.Open("secret"));
            Assert.Equal("log", reader.ReadToEnd());
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
        }
    }

    [Fact]
    public void SupportBundleExporter_Export_WhenDestinationIsUnderLogs_DoesNotIncludeItself()
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var profilePath = CreateTempDirectory();

        try
        {
            ApplicationKit.ProfilePath = profilePath;
            Directory.CreateDirectory(ApplicationKit.LogsPath);
            File.WriteAllText(Path.Combine(ApplicationKit.LogsPath, "app.log"), "log");
            var bundlePath = Path.Combine(ApplicationKit.LogsPath, "support.zip");

            SupportBundleExporter.Export(new SupportBundleOptions
            {
                DestinationFilePath = bundlePath,
                IncludeConfigs = false,
                IncludeLogs = true,
            });

            using var archive = ZipFile.OpenRead(bundlePath);

            Assert.NotNull(archive.GetEntry("logs/app.log"));
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains("support.zip", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains(".tmp.", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
        }
    }

    [Fact]
    public async Task SupportBundleExporter_ExportAsync_WhenDestinationIsUnderLogs_DoesNotIncludeItself()
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var profilePath = CreateTempDirectory();

        try
        {
            ApplicationKit.ProfilePath = profilePath;
            Directory.CreateDirectory(ApplicationKit.LogsPath);
            await File.WriteAllTextAsync(
                Path.Combine(ApplicationKit.LogsPath, "app.log"),
                "log",
                TestContext.Current.CancellationToken);
            var bundlePath = Path.Combine(ApplicationKit.LogsPath, "support.zip");

            await SupportBundleExporter.ExportAsync(
                new SupportBundleOptions
                {
                    DestinationFilePath = bundlePath,
                    IncludeConfigs = false,
                    IncludeLogs = true,
                },
                TestContext.Current.CancellationToken);

            using var archive = ZipFile.OpenRead(bundlePath);

            Assert.NotNull(archive.GetEntry("logs/app.log"));
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains("support.zip", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(archive.Entries, entry => entry.FullName.Contains(".tmp.", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
        }
    }

    [Fact]
    public void ApplicationRetention_ApplyFileRetention_DeletesOldFilesAndKeepsNewest()
    {
        var directoryPath = CreateTempDirectory();
        var oldPath = Path.Combine(directoryPath, "old.log");
        var newestPath = Path.Combine(directoryPath, "newest.log");
        var secondNewestPath = Path.Combine(directoryPath, "second.log");
        File.WriteAllText(oldPath, "old");
        File.WriteAllText(secondNewestPath, "second");
        File.WriteAllText(newestPath, "newest");
        File.SetLastWriteTimeUtc(oldPath, DateTime.UtcNow.AddDays(-10));
        File.SetLastWriteTimeUtc(secondNewestPath, DateTime.UtcNow.AddMinutes(-2));
        File.SetLastWriteTimeUtc(newestPath, DateTime.UtcNow.AddMinutes(-1));

        var result = ApplicationRetention.ApplyFileRetention(directoryPath, new FileRetentionPolicy
        {
            MaxAge = TimeSpan.FromDays(5),
            MaxFiles = 1,
            SearchPattern = "*.log",
        });

        Assert.Equal(2, result.DeletedCount);
        Assert.False(File.Exists(oldPath));
        Assert.False(File.Exists(secondNewestPath));
        Assert.True(File.Exists(newestPath));
    }

    [Fact]
    public void ApplicationRetention_ApplyLogRetention_LeavesCrashReportsForTheirOwnPolicy()
    {
        using var temp = new TemporaryDirectory(prefix: "stagekit-retention");
        var originalProfile = ApplicationKit.ProfilePath;
        try
        {
            ApplicationKit.ProfilePath = temp.DirectoryPath;
            Directory.CreateDirectory(ApplicationKit.LogsPath);
            var crashReportPath = Path.Combine(ApplicationKit.LogsPath, CrashReportsFile.CrashReportsFileName);
            var logPath = Path.Combine(ApplicationKit.LogsPath, "old.log");
            File.WriteAllText(crashReportPath, "{}");
            File.WriteAllText(logPath, "old");
            var old = DateTime.UtcNow.AddDays(-31);
            File.SetLastWriteTimeUtc(crashReportPath, old);
            File.SetLastWriteTimeUtc(logPath, old);

            Assert.Equal(1, ApplicationRetention.ApplyLogRetention().DeletedCount);
            Assert.False(File.Exists(logPath));
            Assert.True(File.Exists(crashReportPath));
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfile;
        }
    }

    [Fact]
    public void ApplicationRetention_ApplyFileRetention_RejectsInvalidLimits()
    {
        var directoryPath = CreateTempDirectory();

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ApplicationRetention.ApplyFileRetention(directoryPath, new FileRetentionPolicy
            {
                MaxAge = TimeSpan.FromSeconds(-1),
            }));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ApplicationRetention.ApplyFileRetention(directoryPath, new FileRetentionPolicy
            {
                MaxFiles = -1,
            }));
    }

    [Fact]
    public void CrashReportsFile_ApplyRetention_RemovesOldAndExcessReports()
    {
        var file = new TestCrashReportsFile
        {
            DirectoryPath = CreateTempDirectory(),
            FileName = $"{Guid.NewGuid():N}.json",
            AutoSave = false,
            TrimCollectionWhenExceeding = 0
        };
        file.EnableSaving();
        var oldReport = new CrashReport(new InvalidOperationException("old"), "test", DateTime.UtcNow.AddDays(-10));
        var keptReport = new CrashReport(new InvalidOperationException("kept"), "test", DateTime.UtcNow.AddMinutes(-1));
        var excessReport = new CrashReport(new InvalidOperationException("excess"), "test", DateTime.UtcNow.AddMinutes(-2));
        file.Add(oldReport);
        file.Add(excessReport);
        file.Add(keptReport);

        var removed = file.ApplyRetention(maxCrashReports: 1, maxAge: TimeSpan.FromDays(5));

        Assert.Equal(2, removed);
        Assert.Single(file);
        Assert.Same(keptReport, file[0]);
        Assert.Equal(1, file.SaveCount);
    }

    [Fact]
    public async Task OnboardingStateFile_Instance_TracksLaunchAndOnboardingState()
    {
        var originalProfilePath = ApplicationKit.ProfilePath;
        var originalFileName = OnboardingStateFile.OnboardingStateFileName;
        var profilePath = CreateTempDirectory();

        try
        {
            ApplicationKit.ProfilePath = profilePath;
            OnboardingStateFile.OnboardingStateFileName = $"{Guid.NewGuid():N}.json";

            var state = OnboardingStateFile.Instance;
            Assert.True(state.IsFirstRun);

            state.RecordLaunch();
            state.RecordLaunch();
            state.CompleteOnboarding("v1");

            Assert.Equal(2, state.LaunchCount);
            Assert.NotNull(state.LastLaunchUtc);
            Assert.False(state.IsFirstRun);
            Assert.Equal("v1", state.OnboardingVersion);
            Assert.True(await state.WaitForDebouncedSaveAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Contains("\"OnboardingVersion\": \"v1\"", File.ReadAllText(state.FilePath));

            state.ResetOnboarding();

            Assert.True(state.IsFirstRun);
        }
        finally
        {
            ApplicationKit.ProfilePath = originalProfilePath;
            OnboardingStateFile.OnboardingStateFileName = originalFileName;
        }
    }

    private static string CreateTempDirectory()
    {
        var directoryPath = Path.Combine(Path.GetTempPath(), "StageKit.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directoryPath);
        return directoryPath;
    }

    private sealed class TestCrashReportsFile : CrashReportsFile
    {
        public void EnableSaving()
        {
            CanSave = true;
            OnLoadedCore(fromFile: false);
        }
    }
}

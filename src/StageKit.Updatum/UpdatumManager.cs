#region

using System.Buffers;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Timers;
using Octokit;
using StageKit.Primitives;
using StageKit.Primitives.Extensions;
using StageKit.Primitives.System;
using StageKit.Runtime;
using StageKit.Runtime.System;
using StageKit.Updatum.Extensions;
using FileMode = System.IO.FileMode;
using ProductHeaderValue = Octokit.ProductHeaderValue;
using Timer = System.Timers.Timer;

#endregion

namespace StageKit.Updatum;

/// <summary>
/// Represents the Updatum class.
/// </summary>
public partial class UpdatumManager : DisposableObject, INotifyPropertyChanged
{
    #region Timer

    /// <summary>
    /// Starts the auto-update check timer.
    /// </summary>
    /// <param name="sender"></param>
    /// <param name="e"></param>
    /// <exception cref="ApiException"/>
    private async void AutoUpdateCheckTimerOnElapsed(object? sender, ElapsedEventArgs e)
    {
        try
        {
            await CheckForUpdatesAsync(_disposeCancellationSource.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            // Disposal cancels any timer-triggered operation.
        }
        catch (Exception ex)
        {
            Debug.WriteLine(ex);
        }
    }

    #endregion

    #region Dispose

    /// <inheritdoc />
    protected override void DisposeManaged()
    {
        _disposeCancellationSource.Cancel();
        if (_autoUpdateCheckTimer is not null)
        {
            _autoUpdateCheckTimer.Stop();
            _autoUpdateCheckTimer.Elapsed -= AutoUpdateCheckTimerOnElapsed;
            _autoUpdateCheckTimer.Dispose();
        }

        _disposeCancellationSource.Dispose();
        _propertyChanged = null;
        CheckForUpdateCompleted = null;
        UpdateFound = null;
        DownloadCompleted = null;
        InstallUpdateCompleted = null;
    }

    #endregion

    #region Events

    /// <summary>
    ///     Multicast event for property change notifications.
    /// </summary>
    private PropertyChangedEventHandler? _propertyChanged;

    /// <summary>
    /// Occurs when a property changes.
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged
    {
        add
        {
            _propertyChanged -= value;
            _propertyChanged += value;
        }
        remove => _propertyChanged -= value;
    }

    /// <summary>
    /// Occurs when the check for update is completed.
    /// </summary>
    public event EventHandler? CheckForUpdateCompleted;

    /// <summary>
    /// Occurs when an update is found.
    /// </summary>
    public event EventHandler? UpdateFound;

    /// <summary>
    /// Occurs when the download is completed.
    /// </summary>
    public event EventHandler<UpdatumDownloadedAsset>? DownloadCompleted;

    /// <summary>
    /// Occurs when the second stage of auto installation is completed.<br/>
    /// This is after unpacking and script creation but before actual install/replace and the killing of the current process.<br/>
    /// This event is useful to perform any custom action before the process is killed, like saving the current state or settings.
    /// </summary>
    public event EventHandler<UpdatumDownloadedAsset>? InstallUpdateCompleted;

    #endregion

    #region Constants

    /// <summary>
    /// The URL of the GitHub homepage.
    /// </summary>
    private const string GitHubUrl = "https://github.com";

    /// <summary>
    /// Token to prevent the app from rerunning after an upgrade.
    /// </summary>
    public const string NoRunAfterUpgradeToken = "$NORUN!";

    /// <summary>
    /// Default buffer size for the download stream.
    /// </summary>
    private const int DefaultBufferSize = 8192;

    /// <summary>
    /// GitHub REST API media type used to retrieve release asset metadata.
    /// </summary>
    private const string GitHubApiMediaType = "application/vnd.github+json";

    /// <summary>
    /// Prefix used by GitHub for SHA-256 release asset digests.
    /// </summary>
    private const string GitHubSha256DigestPrefix = "sha256:";

    private const int PackageInstallTimeoutMilliseconds = 15 * 60 * 1000;

    /// <summary>
    /// Default file extension for Windows installers.
    /// </summary>
    private static readonly string[] WindowsInstallerFileExtensions = [".msi", ".exe"];

    internal enum FlatpakInstallationScope
    {
        User,
        System
    }

    internal readonly record struct LinuxPackageInstallCommand(
        string PackageType,
        string Executable,
        string[] Arguments,
        bool RequiresElevation);

    #endregion

    #region Static Properties

    /// <summary>
    /// Gets the current version of this library (<see cref="UpdatumManager"/>).
    /// </summary>
    public static Version LibraryVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);

    private static Version EntryAssemblyVersion => EntryApplication.AssemblyVersion ?? new Version(0, 0, 0, 0);

    [GeneratedRegex(@"\d+\.\d+(?:\.\d+){0,2}(?:[-_](?:dev|alpha|beta|preview|rc|nightly|canary)\d*)?",
        RegexOptions.IgnoreCase)]
    private static partial Regex ExtractVersionRegex();

    [GeneratedRegex(@"(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])", RegexOptions.CultureInvariant)]
    private static partial Regex Sha256Regex();

    /// <summary>
    /// The default GitHub API options, defaults to save tokens and maximize output up to 30 releases.
    /// </summary>
    /// <remarks>You can use up to 100 releases in PageSize.</remarks>
    public static readonly ApiOptions GitHubApiOptions = new()
    {
        PageCount = 1,
        PageSize = 30
    };

    /// <summary>
    /// Gets the HTTP client used to access the GitHub API.
    /// </summary>
    public static readonly HttpClient HttpClient = new()
    {
        DefaultRequestHeaders =
        {
            UserAgent =
            {
                new ProductInfoHeaderValue(EntryApplication.AssemblyName ?? nameof(UpdatumManager),
                    EntryAssemblyVersion.ToString())
            }
        }
    };

    #endregion

    #region Members

    // Capture the current synchronization context (e.g., UI thread context)
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCancellationSource = new();
    private Timer? _autoUpdateCheckTimer;
    private string _assetRegexPattern = EntryApplication.GenericRuntimeIdentifier;

    #endregion

    #region Properties

    /// <summary>
    /// Gets or sets the <see cref="SynchronizationContext"/> used to dispatch events.<br/>
    /// When set to a non-null value, events such as <see cref="CheckForUpdateCompleted"/>, <see cref="UpdateFound"/>,
    /// <see cref="DownloadCompleted"/>, and <see cref="InstallUpdateCompleted"/> will be raised on the specified context.<br/>
    /// This is useful for UI applications where events need to be handled on the UI thread.
    /// </summary>
    /// <remarks>
    /// By default, the context is captured from <see cref="SynchronizationContext.Current"/> at construction time.<br/>
    /// Set to <c>null</c> to disable context dispatching and raise events on the calling thread.<br/>
    /// For UI applications, typically set this to <c>SynchronizationContext.Current</c> from the UI thread,
    /// or for Avalonia use <c>AvaloniaSynchronizationContext.Current</c>.
    /// </remarks>
    /// <example>
    /// <code>
    /// // Capture UI context when creating the manager on the UI thread
    /// var manager = new UpdatumManager(...);
    /// // Context is captured automatically, or set explicitly:
    /// manager.EventSynchronizationContext = SynchronizationContext.Current;
    /// </code>
    /// </example>
    public SynchronizationContext? EventSynchronizationContext { get; set; } = SynchronizationContext.Current;

    /// <summary>
    /// Gets the GitHub client used to access releases and release asset metadata through the GitHub API.
    /// </summary>
    public GitHubClient GithubClient { get; } =
        new(new ProductHeaderValue(EntryApplication.AssemblyName ?? nameof(UpdatumManager),
            EntryAssemblyVersion.ToString()));

    /// <summary>
    /// Gets the HTTP client used to download release assets and checksum files.
    /// </summary>
    /// <remarks>Defaults to <see cref="HttpClient"/>. Set this during construction to customize transport behavior.</remarks>
    public HttpClient AssetHttpClient { get; init; } = HttpClient;

    /// <summary>
    /// Gets or sets whether a GitHub SHA-256 digest or matching SHA-256 sidecar is required before a downloaded
    /// update is accepted.
    /// </summary>
    public bool RequireAssetChecksum
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets or sets the suffix appended to a release asset name to locate its fallback SHA-256 checksum asset.
    /// </summary>
    /// <remarks>Defaults to <c>.sha256</c>.</remarks>
    public string AssetChecksumSuffix
    {
        get;
        set
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(value);
            RaiseAndSetIfChanged(ref field, value);
        }
    } = ".sha256";

    /// <summary>
    /// Gets or sets an application-provided verifier for platform-specific asset signatures.
    /// </summary>
    /// <remarks>
    /// The callback receives the downloaded file path and should validate the signature and trust chain appropriate
    /// for the package type, such as Authenticode on Windows or code signing on macOS.
    /// </remarks>
    public Func<string, CancellationToken, ValueTask<bool>>? AssetSignatureVerifier
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets or sets whether download must fail when no signature verifier is configured or signature validation fails.
    /// </summary>
    public bool RequireAssetSignatureVerification
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets the auto updater timer. Use this to start or stop the timer for your timed auto checks.
    /// </summary>
    public Timer AutoUpdateCheckTimer
    {
        get
        {
            if (_autoUpdateCheckTimer is null)
            {
                _autoUpdateCheckTimer = new Timer(TimeSpan.FromHours(12))
                {
                    AutoReset = true
                };

                _autoUpdateCheckTimer.Elapsed += AutoUpdateCheckTimerOnElapsed;
            }

            return _autoUpdateCheckTimer;
        }
    }

    /// <summary>
    /// Gets or sets the current version of the application.
    /// </summary>
    /// <remarks>
    /// When it has the same number as the entry assembly informational version, update checks also use that version's
    /// prerelease suffix, so <c>1.2.0-beta</c> is offered <c>1.2.0</c>.
    /// </remarks>
    public Version CurrentVersion { get; init; } = EntryAssemblyVersion;

    /// <summary>
    /// Gets the owner of the repository.
    /// </summary>
    public required string Owner { get; init; }

    /// <summary>
    /// Gets the name of the repository.
    /// </summary>
    public required string Repository { get; init; }

    /// <summary>
    /// Gets the full GitHub repository URL.
    /// </summary>
    public string RepositoryUrl => $"{GitHubUrl}/{Owner}/{Repository}";

    /// <summary>
    /// Gets or sets whatever to fetch only the latest release or all releases.
    /// Note that fetching all releases can waste more tokens and memory.
    /// </summary>
    /// <remarks>By default, it will only fetch 100 releases and 1 page to spare tokens, can be configurable via <see cref="GitHubApiOptions"/></remarks>
    public bool FetchOnlyLatestRelease
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether pre-release versions are allowed.<br />
    /// Example: v1.0.0-alpha, v1.0.0-beta, v1.0.0-rc1
    /// </summary>
    public bool AllowPreReleases
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets the last time the repository was checked for updates.
    /// </summary>
    public DateTime LastCheckDateTime
    {
        get;
        private set => RaiseAndSetIfChanged(ref field, value);
    } = DateTime.MinValue;

    /// <summary>
    /// Gets the list of all releases (unfiltered) for the repository.
    /// </summary>
    /// <remarks>Returns empty when never checked for update.</remarks>
    public IReadOnlyList<Release> Releases
    {
        get;
        private set => RaiseAndSetIfChanged(ref field, value);
    } = [];

    /// <summary>
    /// Gets the releases ahead of the current version.
    /// </summary>
    /// <remarks>Returns empty when never checked for update.</remarks>
    public IReadOnlyList<Release> ReleasesAhead
    {
        get;
        private set
        {
            if (!RaiseAndSetIfChanged(ref field, value))
            {
                return;
            }

            RaisePropertyChanged(nameof(ReleasesAheadCount));
            RaisePropertyChanged(nameof(LatestRelease));
            RaisePropertyChanged(nameof(LatestReleaseTagVersionStr));
            RaisePropertyChanged(nameof(IsUpdateAvailable));
        }
    } = [];

    /// <summary>
    /// Gets the number of releases ahead of the current version.
    /// </summary>
    public int ReleasesAheadCount => ReleasesAhead.Count;

    /// <summary>
    /// Gets if there are any updates available.
    /// </summary>
    [MemberNotNullWhen(true, nameof(LatestRelease), nameof(LatestReleaseTagVersionStr))]
    public bool IsUpdateAvailable => ReleasesAheadCount > 0;

    /// <summary>
    /// Gets the latest release for the repository.
    /// </summary>
    public Release? LatestRelease => ReleasesAhead.Count > 0 ? ReleasesAhead[0] : null;

    /// <summary>
    /// Gets the latest release tag version.
    /// </summary>
    public string? LatestReleaseTagVersionStr => LatestRelease?.GetTagVersionStr();

    /// <summary>
    /// Gets the <see cref="Regex"/> object used to match the asset name.
    /// </summary>
    public Regex? AssetRegex { get; private set; }

    /// <summary>
    /// Gets or sets the regex pattern to match with the asset name.
    /// </summary>
    /// <remarks>Defaults to <see cref="EntryApplication.GenericRuntimeIdentifier"/>.</remarks>
    public string AssetRegexPattern
    {
        get => _assetRegexPattern;
        set
        {
            if (!RaiseAndSetIfChanged(ref _assetRegexPattern, value))
            {
                return;
            }

            AssetRegex = string.IsNullOrWhiteSpace(value)
                ? null
                : new Regex(value, RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>
    /// Gets or sets the required asset extension when multiple assets target the same platform.
    /// </summary>
    /// <remarks>Use this option when you have multiple assets for same platform, ie: Windows in MSI and ZIP.</remarks>
    public string? AssetExtensionFilter
    {
        get;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                value = value.Trim();
                if (value[0] != '.')
                {
                    value = $".{value}";
                }
            }

            RaiseAndSetIfChanged(ref field, value);
        }
    }


    /// <summary>
    /// Gets the number of times the updater checked for updates.
    /// </summary>
    public int CheckForUpdateCount
    {
        get;
        private set => RaiseAndSetIfChanged(ref field, value);
    }


    /// <summary>
    /// Gets or sets the interval in seconds to update the download progress statistics.
    /// </summary>
    /// <remarks>A value of 0 will always report the progress on each read chunk.</remarks>
    public double DownloadProgressUpdateFrequencySeconds
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    } = 0.1;

    /// <summary>
    /// Gets the total size of the download in bytes.
    /// </summary>
    public long DownloadSizeBytes
    {
        get;
        private set
        {
            if (!RaiseAndSetIfChanged(ref field, value))
            {
                return;
            }

            RaisePropertyChanged(nameof(DownloadSizeMegabytes));
            RaisePropertyChanged(nameof(DownloadedPercentage));
        }
    } = -1;

    /// <summary>
    /// Gets the current downloaded size in bytes.
    /// </summary>
    public long DownloadedBytes
    {
        get;
        private set
        {
            if (!RaiseAndSetIfChanged(ref field, value))
            {
                return;
            }

            RaisePropertyChanged(nameof(DownloadedMegabytes));
            RaisePropertyChanged(nameof(DownloadedPercentage));
        }
    }

    /// <summary>
    /// Gets the total size of the download in megabytes.
    /// </summary>
    public double DownloadSizeMegabytes => DownloadSizeBytes > 0
        ? Math.Round(DownloadSizeBytes / 1024.0 / 1024.0, 2, MidpointRounding.AwayFromZero)
        : double.NaN;

    /// <summary>
    /// Gets the current downloaded size in megabytes.
    /// </summary>
    public double DownloadedMegabytes => DownloadedBytes > 0
        ? Math.Round(DownloadedBytes / 1024.0 / 1024.0, 2, MidpointRounding.AwayFromZero)
        : 0.0;

    /// <summary>
    /// Gets the current downloaded percentage of the progress from 0% to 100%.
    /// </summary>
    public double DownloadedPercentage => DownloadSizeBytes > 0
        ? Math.Round(DownloadedBytes / (double)DownloadSizeBytes * 100.0, 2, MidpointRounding.AwayFromZero)
        : 0.0;

    /// <summary>
    /// Gets or sets the type of Windows executable used to install updates.<br/>
    /// Use <see cref="UpdatumWindowsExeType.Auto"/> to let the updater infer the type based on the asset file signature.<br/>
    /// Use <see cref="UpdatumWindowsExeType.Installer"/> for installer packages (.exe installers).<br/>
    /// Use <see cref="UpdatumWindowsExeType.SingleFileApp"/> for single-file executables (.exe).<br/>
    /// </summary>
    /// <remarks>Executable files (.exe) can either be installers or single-file apps, the recommendations are:<br/>
    /// - If you have the two types on your assets leave this to <see cref="UpdatumWindowsExeType.Auto"/>,
    /// this can lead to false positives if your app have raw strings that share installer signatures, eg. 'Inno Setup'.<br/>
    /// - If you build and only have single-file app or installer, configure accordingly to prevent false positives.</remarks>
    public UpdatumWindowsExeType InstallUpdateWindowsExeType
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets or sets the arguments to pass to the installer when using the auto installer under Windows.
    /// </summary>
    /// <remarks>For msi, exe. Can be used for a silent installation.</remarks>
    /// <example>/qb = Basic MSI installation.</example>
    public string? InstallUpdateWindowsInstallerArguments
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets or sets the strategy used to determine the executable file name when installing an update for single-file applications.
    /// </summary>
    public UpdatumSingleFileExecutableNameStrategy InstallUpdateSingleFileExecutableNameStrategy
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// <p>Gets or sets the fallback name of the single file executable or directory to use for the auto updater when unable to infer from current running file.</p>
    /// <p>Use {0} token to be replaced with the downloaded tag version.</p>
    /// <p>A null or empty value will use the downloaded file name instead as fallback.</p>
    /// </summary>
    /// <example>MyAppName_v{0}</example>
    public string? InstallUpdateSingleFileExecutableName
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets or sets a value indicating whether the auto updater should locally code-sign macOS applications.
    /// </summary>
    public bool InstallUpdateCodesignMacOSApp
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets or sets a custom script to inject into the auto updater script.
    /// Will be injected before run the upgraded application.
    /// </summary>
    public string? InstallUpdateInjectCustomScript
    {
        get;
        set => RaiseAndSetIfChanged(ref field, value);
    }

    /// <summary>
    /// Gets the current state of the updater.
    /// </summary>
    public UpdatumState State
    {
        get;
        private set
        {
            if (!RaiseAndSetIfChanged(ref field, value))
            {
                return;
            }

            RaisePropertyChanged(nameof(IsBusy));
        }
    }

    /// <summary>
    /// Gets if the updater is busy doing any check or operation.
    /// </summary>
    public bool IsBusy => State != UpdatumState.None;

    #endregion

    #region Constructor

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdatumManager"/> class and try to infer the <see cref="Owner"/> and <see cref="Repository"/> from RepositoryUrl from the assembly metadata.
    /// </summary>
    /// <remarks>Warning: Only use this constructor when the RepositoryUrl is well-defined on your entry assembly, or it will throw exceptions.</remarks>
    /// <exception cref="InvalidOperationException">When unable to infer from the RepositoryUrl.</exception>
    public UpdatumManager()
    {
        if (!string.IsNullOrWhiteSpace(_assetRegexPattern))
        {
            AssetRegex = new Regex(_assetRegexPattern,
                RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
                TimeSpan.FromSeconds(1));
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdatumManager"/> class with the specified parameters.
    /// </summary>
    /// <param name="repositoryUrl">The full GitHub repository url, must starts with: https://github.com/, if null or empty it will try to infer from the assembly RepositoryUrl metadata.</param>
    /// <param name="currentVersion">Your app version that is current running, if <c>null</c>, it will fetch the version from EntryAssembly.</param>
    /// <param name="gitHubCredentials">Pass the GitHub credentials if required, for extra tokens or visibility.</param>
    /// <exception cref="ArgumentException">When unable to infer from the <paramref name="repositoryUrl"/>.</exception>
    [SetsRequiredMembers]
    public UpdatumManager(string? repositoryUrl, Version? currentVersion = null,
        Credentials? gitHubCredentials = null) : this()
    {
        if (string.IsNullOrWhiteSpace(repositoryUrl))
        {
            repositoryUrl = EntryApplication.AssemblyRepositoryUrl;
        }

        if (string.IsNullOrWhiteSpace(repositoryUrl))
        {
            throw new ArgumentNullException(nameof(repositoryUrl),
                "Unable to infer from the RepositoryUrl, maybe missing from assembly metadata.");
        }

        if (!repositoryUrl.StartsWith(GitHubUrl, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Unable to infer from the url, expecting to start with: <{GitHubUrl}>, got <{repositoryUrl}>.",
                nameof(repositoryUrl));
        }

        var match = Regex.Match(repositoryUrl, @$"{Regex.Escape(GitHubUrl)}\/([a-zA-Z0-9-]+)\/([a-zA-Z\d\-_.]+)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            throw new ArgumentException("Unable to infer from the url, regex failed to acquire owner/repo.",
                nameof(repositoryUrl));
        }

        if (match.Groups.Count < 3)
        {
            throw new ArgumentException(
                $"Unable to infer from the url, regex failed to acquire the groups, expecting >=3, got {match.Groups.Count}.",
                nameof(repositoryUrl));
        }

        if (currentVersion is not null)
        {
            CurrentVersion = currentVersion;
        }

        if (gitHubCredentials is not null)
        {
            GithubClient.Credentials = gitHubCredentials;
        }

        Owner = match.Groups[1].Value;
        Repository = match.Groups[2].Value;
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="UpdatumManager"/> class with the specified parameters.
    /// </summary>
    /// <param name="owner">The repository owner</param>
    /// <param name="repository">The repository name</param>
    /// <param name="currentVersion">Your app version that is current running, if <c>null</c>, it will fetch the version from EntryAssembly.</param>
    /// <param name="gitHubCredentials">Pass the GitHub credentials if required, for extra tokens or visibility.</param>
    [SetsRequiredMembers]
    public UpdatumManager(string owner, string repository, Version? currentVersion = null,
        Credentials? gitHubCredentials = null) : this()
    {
        if (currentVersion is not null)
        {
            CurrentVersion = currentVersion;
        }

        if (gitHubCredentials is not null)
        {
            GithubClient.Credentials = gitHubCredentials;
        }

        Owner = owner;
        Repository = repository;
    }

    [SetsRequiredMembers]
    internal UpdatumManager(string owner, string repository, GitHubClient githubClient) : this(owner, repository)
    {
        ArgumentNullException.ThrowIfNull(githubClient);
        GithubClient = githubClient;
    }

    #endregion

    #region Methods

    /// <summary>
    /// Checks for updates in the repository.
    /// </summary>
    /// <param name="baseVersion">The version against which available releases are compared.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    /// <returns><c>True</c> if an update is found; otherwise, <c>false</c>.</returns>
    public async Task<bool> CheckForUpdatesAsync(Version baseVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(baseVersion);
        return await CheckForUpdatesAsync(new ReleaseVersion(baseVersion, []), cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> CheckForUpdatesAsync(ReleaseVersion baseVersion, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        using var linkedCancellationSource =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCancellationSource.Token);
        var operationCancellationToken = linkedCancellationSource.Token;
        if (!await _operationGate.WaitAsync(0, operationCancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        var timerState = _autoUpdateCheckTimer is not null && _autoUpdateCheckTimer.Enabled;

        try
        {
            State = UpdatumState.CheckingForUpdate;
            LastCheckDateTime = DateTime.Now;
            CheckForUpdateCount++;

            // Stop the timer while checking to prevent overlapping elapsed callbacks.
            if (timerState)
            {
                AutoUpdateCheckTimer.Stop();
            }

            if (FetchOnlyLatestRelease)
            {
                var release = await GithubClient.Repository.Release.GetLatest(Owner, Repository)
                    .WaitAsync(operationCancellationToken).ConfigureAwait(false);
                Releases = [release];
            }
            else
            {
                Releases = await GithubClient.Repository.Release.GetAll(Owner, Repository, GitHubApiOptions)
                    .WaitAsync(operationCancellationToken).ConfigureAwait(false);
            }

            ReleasesAhead = SelectReleasesAhead(Releases, baseVersion);
            if (IsUpdateAvailable)
            {
                RaiseEvent(UpdateFound);
            }
        }
        finally
        {
            State = UpdatumState.None;
            _operationGate.Release();
            if (timerState && !IsDisposed)
            {
                AutoUpdateCheckTimer.Start();
            }

            RaiseEvent(CheckForUpdateCompleted);
        }

        return IsUpdateAvailable;
    }

    internal IReadOnlyList<Release> SelectReleasesAhead(IEnumerable<Release> releases, Version baseVersion)
    {
        return SelectReleasesAhead(releases, new ReleaseVersion(baseVersion, []));
    }

    internal IReadOnlyList<Release> SelectReleasesAhead(IEnumerable<Release> releases, ReleaseVersion baseVersion)
    {
        var eligible = new List<(Release Release, ReleaseVersion Version)>();
        foreach (var release in releases)
        {
            if (release.Draft || release.PublishedAt is null || release.Assets.Count == 0 ||
                !AllowPreReleases && release.Prerelease)
            {
                continue;
            }

            var version = ReleaseVersion.Parse(release.GetTagVersionStr());
            if (version is null || version.CompareTo(baseVersion) <= 0 || GetCompatibleReleaseAsset(release) is null)
            {
                continue;
            }

            eligible.Add((release, version));
        }

        return eligible.OrderByDescending(item => item.Version).Select(item => item.Release).ToArray();
    }

    /// <summary>
    /// Checks for updates in the repository relative to <see cref="CurrentVersion"/>.
    /// </summary>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    /// <returns><c>True</c> if an update is found; otherwise, <c>false</c>.</returns>
    public Task<bool> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        return CheckForUpdatesAsync(
            ReleaseVersion.FromCurrent(CurrentVersion, EntryApplication.AssemblyInformationalVersion), cancellationToken);
    }

    /// <summary>
    /// Gets the formatted changelog of the releases ahead of the current version.
    /// </summary>
    /// <param name="maxReleases">The maximum number of releases to return. Use a value &lt;= 0 to return all updates.</param>
    /// <param name="reverseDisplayOrder"><see langword="true"/> reverses the output order so the latest version appears at the end instead of the beginning.</param>
    /// <returns>The formatted changelog, or <see langword="null"/> when no update is available.</returns>
    public string? GetChangelog(int maxReleases = -1, bool reverseDisplayOrder = false)
    {
        if (!IsUpdateAvailable)
        {
            return null;
        }

        var sb = new StringBuilder();

        var count = 0;
        var releaseDiffNumber = ReleasesAhead.Count;
        var list = reverseDisplayOrder ? ReleasesAhead.Reverse() : ReleasesAhead;

        foreach (var release in list)
        {
            count++;
            if (maxReleases > 0 && count > maxReleases)
            {
                break;
            }

            sb.AppendLine($"## {release.Name}");
            sb.AppendLine();
            sb.AppendLine($"> Release date: {release.PublishedAt}  ");
            sb.AppendLine($"> Release diff: {(reverseDisplayOrder ? count : releaseDiffNumber)}");
            sb.AppendLine();
            sb.AppendLine(release.Body);
            sb.AppendLine();
            sb.AppendLine("---");
            sb.AppendLine();
            releaseDiffNumber--;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Gets the formatted changelog of the releases ahead of the current version.
    /// </summary>
    /// <param name="reverseDisplayOrder"><see langword="true"/> reverses the output order so the latest version appears at the end instead of the beginning.</param>
    /// <param name="maxReleases">The maximum number of releases to return. Use a value &lt;= 0 to return all updates.</param>
    /// <returns>The formatted changelog, or <see langword="null"/> when no update is available.</returns>
    public string? GetChangelog(bool reverseDisplayOrder, int maxReleases = -1)
    {
        return GetChangelog(maxReleases, reverseDisplayOrder);
    }

    /// <summary>
    /// Gets the correct and compatible <see cref="ReleaseAsset"/> for the running system and application type
    /// based on the <see cref="AssetRegexPattern"/> and <see cref="AssetExtensionFilter"/>.<br/>
    /// </summary>
    /// <param name="release">The release where you want to get the compatible asset.</param>
    /// <remarks>
    /// When multiple matching assets are found without providing <see cref="AssetExtensionFilter"/>,
    /// it will try to infer based on `EntryApplication` bundle type, which searches and defaults to:<br/>
    ///   - Windows:<br/>
    ///     - <c>.exe</c> if running under single-file (`PublishSingleFile`)<br/>
    ///     - Otherwise, defaults to <c>.msi</c><br/>
    ///   - Linux:<br/>
    ///     - <c>AppImage</c>, <c>Flatpak</c>, <c>.deb</c>, <c>.rpm</c>, <c>.pkg.tar.zst</c>, or <c>.snap</c>
    ///       when running from the corresponding package type<br/>
    ///     - Otherwise, defaults to <c>.zip</c><br/>
    ///   - If none of the above matches, it will fall back to the first matching asset
    /// Archives using .tar and .tar.gz can be installed; .tar.bz2 and .tar.xz are excluded from selection.
    /// </remarks>
    /// <returns>The <see cref="ReleaseAsset"/> for the current system and app type, if not found, return <c>null</c>.</returns>
    public ReleaseAsset? GetCompatibleReleaseAsset(Release release)
    {
        if (release.Assets.Count == 0)
        {
            return null;
        }

        var checksumAssetNames = release.Assets
            .Select(asset => $"{asset.Name}{AssetChecksumSuffix}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var candidateAssets = new List<ReleaseAsset>();
        foreach (var asset in release.Assets)
        {
            if (checksumAssetNames.Contains(asset.Name) ||
                asset.Name.EndsWith(".tar.bz2", StringComparison.OrdinalIgnoreCase) ||
                asset.Name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (AssetRegex is not null && !AssetRegex.IsMatch(asset.Name))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(AssetExtensionFilter) &&
                !asset.Name.EndsWith(AssetExtensionFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            candidateAssets.Add(asset);
        }

        if (candidateAssets.Count == 0)
        {
            return null;
        }

        if (candidateAssets.Count == 1)
        {
            return candidateAssets[0];
        }

        // Multiple assets found, no extension filter is set, perform extra guess check.
        // Try to infer the best asset based on the EntryApplication bundle.
        if (string.IsNullOrWhiteSpace(AssetExtensionFilter))
        {
            foreach (var extension in GetPreferredAssetExtensions())
            {
                var preferredAsset =
                    candidateAssets.FirstOrDefault(asset => AssetNameMatchesExtension(asset.Name, extension));
                if (preferredAsset is not null)
                {
                    return preferredAsset;
                }
            }
        }

        return candidateAssets[0];
    }

    /// <summary>
    /// Gets the asset extensions to try, most preferred first, for the current packaging type.
    /// </summary>
    /// <returns>An ordered array of extensions.</returns>
    /// <remarks>
    /// macOS reports <see cref="ApplicationPackagingType.MacOSAppBundle"/> regardless of how the bundle was
    /// originally delivered, so the bundle formats fall back to each other instead of resolving to a single
    /// extension.
    /// </remarks>
    internal static string[] GetPreferredAssetExtensions()
    {
        if (EntryApplication.PackagingType is ApplicationPackagingType.DotNetSingleFile)
        {
            if (OperatingSystem.IsWindows())
            {
                return [".exe", ".msi", ".zip"];
            }

            return
            [
                ApplicationPackagingInfo.KnownPackagingTypes[ApplicationPackagingType.DotNetSingleFile].Extensions
                    .FirstOrDefault(ext =>
                        !string.IsNullOrWhiteSpace(ext) &&
                        !ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)) ??
                ".bin"
            ];
        }

        return ApplicationPackagingInfo.KnownPackagingTypes
            .Where(kvp => kvp.Value.IsSupportedOnCurrentPlatform
                          && kvp.Key is not (ApplicationPackagingType.None or ApplicationPackagingType.DotNetSingleFile)
                          && (kvp.Key == EntryApplication.PackagingType || !kvp.Value.DistroSpecific))
            .OrderBy(pair => pair.Key == EntryApplication.PackagingType ? 0
                : pair.Key == ApplicationPackagingType.Portable ? 2
                : 1)
            .SelectMany(pair => pair.Value.Extensions)
            .DistinctBy(s => s)
            .ToArray();
    }


    private static bool AssetNameMatchesExtension(string assetName, string extension)
    {
        return string.IsNullOrWhiteSpace(extension)
            ? string.IsNullOrWhiteSpace(Path.GetExtension(assetName))
            : assetName.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Downloads the latest release for the current system.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns>A <see cref="UpdatumDownloadedAsset"/> object, otherwise returns null if failed.</returns>
    /// <exception cref="ArgumentNullException"/>
    /// <exception cref="OperationCanceledException"/>
    /// <exception cref="HttpRequestException"/>
    public Task<UpdatumDownloadedAsset?> DownloadUpdateAsync(CancellationToken cancellationToken)
    {
        return DownloadUpdateAsync(null, cancellationToken);
    }

    /// <summary>
    /// Downloads a release for the current system.
    /// </summary>
    /// <param name="release">The release to download.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>A <see cref="UpdatumDownloadedAsset"/> object, otherwise returns null if failed.</returns>
    /// <exception cref="ArgumentNullException">Thrown when release is null after resolution.</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled.</exception>
    /// <exception cref="ApiException">Thrown when GitHub release asset metadata cannot be retrieved.</exception>
    /// <exception cref="HttpRequestException">Thrown when the HTTP request fails.</exception>
    /// <exception cref="IOException">Thrown when file operations fail.</exception>
    public async Task<UpdatumDownloadedAsset?> DownloadUpdateAsync(Release? release = null,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        using var linkedCancellationSource =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCancellationSource.Token);
        var operationCancellationToken = linkedCancellationSource.Token;
        if (!await _operationGate.WaitAsync(0, operationCancellationToken).ConfigureAwait(false))
        {
            return null;
        }

        string? temporaryDirectoryPath = null;
        UpdatumDownloadedAsset? download = null;

        try
        {
            State = UpdatumState.DownloadingUpdate;
            DownloadedBytes = 0;
            DownloadSizeBytes = -1;

            release ??= LatestRelease;
            ArgumentNullException.ThrowIfNull(release);

            var asset = GetCompatibleReleaseAsset(release);
            if (asset is null)
            {
                return null;
            }

            ValidateAssetFileName(asset.Name);
            temporaryDirectoryPath = CreateDownloadWorkspace(
                EntryApplication.IsLinuxFlatpak,
                Environment.GetEnvironmentVariable("XDG_CACHE_HOME"));
            var targetPath = Path.Combine(temporaryDirectoryPath, asset.Name);

            using var request = CreateAssetRequest(asset);

            using var response = await AssetHttpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, operationCancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? asset.Size;
            DownloadSizeBytes = totalBytes > 0 ? totalBytes : -1;

            long totalRead = 0;
            await using (var fileStream = new SafeFileStream(targetPath))
            await using (var contentStream =
                         await response.Content.ReadAsStreamAsync(operationCancellationToken).ConfigureAwait(false))
            {
                var lastReportTime = Stopwatch.GetTimestamp();
                var buffer = ArrayPool<byte>.Shared.Rent(DefaultBufferSize);
                try
                {
                    int bytesRead;
                    while ((bytesRead = await contentStream
                               .ReadAsync(buffer.AsMemory(0, buffer.Length), operationCancellationToken)
                               .ConfigureAwait(false)) > 0)
                    {
                        await fileStream
                            .WriteAsync(new ReadOnlyMemory<byte>(buffer, 0, bytesRead), operationCancellationToken)
                            .ConfigureAwait(false);
                        totalRead += bytesRead;

                        // Display progress every x seconds or on final chunk
                        var currentTimestamp = Stopwatch.GetTimestamp();
                        var elapsedTimeSpan = Stopwatch.GetElapsedTime(lastReportTime, currentTimestamp);
                        if (elapsedTimeSpan.TotalSeconds >= DownloadProgressUpdateFrequencySeconds ||
                            totalRead == totalBytes)
                        {
                            DownloadedBytes = totalRead;
                            lastReportTime = currentTimestamp;
                        }
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await fileStream.CommitAsync(operationCancellationToken).ConfigureAwait(false);
            }

            if (totalBytes > 0 && totalRead != totalBytes || asset.Size > 0 && totalRead != asset.Size)
            {
                throw new InvalidDataException(
                    $"Downloaded asset length was {totalRead} bytes; expected HTTP length {totalBytes} and asset size {asset.Size} bytes.");
            }

            DownloadedBytes = totalRead;
            var sha256 = await VerifyAssetChecksumAsync(release, asset, targetPath, operationCancellationToken)
                .ConfigureAwait(false);
            var isSignatureVerified = await VerifyAssetSignatureAsync(targetPath, operationCancellationToken)
                .ConfigureAwait(false);
            download = new UpdatumDownloadedAsset(release, asset, targetPath)
            {
                Sha256 = sha256,
                ExpectedSha256 = sha256,
                IsSignatureVerified = isSignatureVerified,
                TemporaryDirectoryPath = temporaryDirectoryPath
            };
        }
        catch
        {
            DownloadedBytes = 0;
            DeleteTemporaryWorkspace(temporaryDirectoryPath);

            throw;
        }
        finally
        {
            State = UpdatumState.None;
            _operationGate.Release();
        }

        if (download is not null)
        {
            RaiseEvent(DownloadCompleted, download);
        }

        return download;
    }

    private HttpRequestMessage CreateAssetRequest(ReleaseAsset asset)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, asset.BrowserDownloadUrl);

        // Browser download URLs cannot authenticate downloads from private repositories.
        if (GithubClient.Credentials.AuthenticationType == AuthenticationType.Anonymous)
        {
            return request;
        }

        request.RequestUri = GetTrustedGitHubApiUri(asset.Url);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));

        switch (GithubClient.Credentials.AuthenticationType)
        {
            case AuthenticationType.Basic:
                var header =
                    Convert.ToBase64String(
                        Encoding.ASCII.GetBytes(
                            $"{GithubClient.Credentials.Login}:{GithubClient.Credentials.Password}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", header);
                break;
            case AuthenticationType.Oauth:
            case AuthenticationType.Bearer:
                request.Headers.Authorization =
                    new AuthenticationHeaderValue("Bearer", GithubClient.Credentials.GetToken());
                break;
            case AuthenticationType.Anonymous:
                break;
            default:
                request.Dispose();
                throw new InvalidOperationException(
                    $"Unexpected value for {nameof(GithubClient.Credentials.AuthenticationType)}: {GithubClient.Credentials.AuthenticationType}");
        }

        return request;
    }

    private async Task<string?> VerifyAssetChecksumAsync(
        Release release,
        ReleaseAsset asset,
        string targetPath,
        CancellationToken cancellationToken)
    {
        var gitHubDigest = await GetGitHubAssetDigestAsync(asset, cancellationToken).ConfigureAwait(false);
        Debug.WriteLine($"GitHub digest for release asset '{asset.Name}': {gitHubDigest}");
        if (!string.IsNullOrWhiteSpace(gitHubDigest) &&
            gitHubDigest.StartsWith(GitHubSha256DigestPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var hashText = gitHubDigest[GitHubSha256DigestPrefix.Length..];
            if (hashText.Length != 64 || !Sha256Regex().IsMatch(hashText))
            {
                throw new InvalidDataException(
                    $"GitHub returned an invalid SHA-256 digest for release asset '{asset.Name}'.");
            }

            Debug.WriteLine($"Verifying SHA-256 digest for release asset '{asset.Name}': {hashText}");

            return await VerifySha256Async(asset, targetPath, Convert.FromHexString(hashText), cancellationToken)
                .ConfigureAwait(false);
        }

        var checksumAssetName = $"{asset.Name}{AssetChecksumSuffix}";
        var checksumAsset = release.Assets.FirstOrDefault(candidate =>
            candidate.Name.Equals(checksumAssetName, StringComparison.OrdinalIgnoreCase));

        if (checksumAsset is null)
        {
            if (RequireAssetChecksum)
            {
                throw new InvalidDataException(
                    $"Release asset '{asset.Name}' has neither a GitHub SHA-256 digest nor a matching " +
                    $"'{checksumAssetName}' checksum asset.");
            }

            return null;
        }

        using var request = CreateAssetRequest(checksumAsset);
        using var response = await AssetHttpClient
            .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        await using var checksumStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var checksumBytes = new byte[4097];
        var checksumLength = 0;
        while (checksumLength < checksumBytes.Length)
        {
            var read = await checksumStream.ReadAsync(checksumBytes.AsMemory(checksumLength), cancellationToken)
                .ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            checksumLength += read;
        }

        if (checksumLength > 4096)
        {
            throw new InvalidDataException($"Checksum asset '{checksumAsset.Name}' is unexpectedly large.");
        }

        var checksumText = Encoding.UTF8.GetString(checksumBytes, 0, checksumLength);
        var match = Sha256Regex().Match(checksumText);
        if (!match.Success)
        {
            throw new InvalidDataException($"Checksum asset '{checksumAsset.Name}' does not contain a SHA-256 hash.");
        }

        return await VerifySha256Async(asset, targetPath, Convert.FromHexString(match.Value), cancellationToken)
            .ConfigureAwait(false);
    }

    internal virtual async Task<string?> GetGitHubAssetDigestAsync(
        ReleaseAsset asset,
        CancellationToken cancellationToken)
    {
        var assetApiUri = GetTrustedGitHubApiUri(asset.Url);
        var response = await GithubClient.Connection
            .Get<GitHubReleaseAssetMetadata>(
                assetApiUri,
                new Dictionary<string, string>(),
                GitHubApiMediaType,
                cancellationToken)
            .ConfigureAwait(false);

        return response.Body.Digest;
    }

    private Uri GetTrustedGitHubApiUri(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            throw new InvalidDataException($"Release asset API URL '{url}' is not an absolute URL.");
        }

        var baseAddress = GithubClient.Connection.BaseAddress;
        if (!uri.Scheme.Equals(baseAddress.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !uri.IdnHost.Equals(baseAddress.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            uri.Port != baseAddress.Port)
        {
            throw new InvalidDataException(
                $"Release asset API URL '{uri}' does not match the configured GitHub API origin '{baseAddress}'.");
        }

        return uri;
    }

    private static async Task<string> VerifySha256Async(
        ReleaseAsset asset,
        string targetPath,
        byte[] expectedHash,
        CancellationToken cancellationToken)
    {
        await using var fileStream = new FileStream(targetPath, FileMode.Open, FileAccess.Read,
            FileShare.Read, DefaultBufferSize, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var actualHash = await SHA256.HashDataAsync(fileStream, cancellationToken).ConfigureAwait(false);
        if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
        {
            throw new InvalidDataException($"SHA-256 verification failed for release asset '{asset.Name}'.");
        }

        Debug.WriteLine(
            $"SHA-256 verification succeeded for release asset '{asset.Name}': {Convert.ToHexString(actualHash)}");

        return Convert.ToHexString(actualHash);
    }

    private sealed record GitHubReleaseAssetMetadata
    {
        public string? Digest { get; init; }
    }

    private async ValueTask<bool> VerifyAssetSignatureAsync(string targetPath, CancellationToken cancellationToken)
    {
        if (AssetSignatureVerifier is null)
        {
            if (RequireAssetSignatureVerification)
            {
                throw new InvalidDataException(
                    "Asset signature verification is required, but no verifier is configured.");
            }

            return false;
        }

        if (!await AssetSignatureVerifier(targetPath, cancellationToken).ConfigureAwait(false))
        {
            throw new InvalidDataException(
                $"Signature verification failed for release asset '{Path.GetFileName(targetPath)}'.");
        }

        return true;
    }

    private static void ValidateAssetFileName(string assetName)
    {
        if (!FileUtilities.IsPathLeafName(assetName))
        {
            throw new InvalidDataException($"Release asset name '{assetName}' is not a safe file name.");
        }
    }

    private static void DeleteTemporaryWorkspace(string? temporaryDirectoryPath)
    {
        if (string.IsNullOrWhiteSpace(temporaryDirectoryPath))
        {
            return;
        }

        try
        {
            if (Directory.Exists(temporaryDirectoryPath))
            {
                Directory.Delete(temporaryDirectoryPath, true);
            }
        }
        catch
        {
            // Cleanup is best effort and must not hide the original failure.
        }
    }

    internal static string CreateDownloadWorkspace(bool isLinuxFlatpak, string? flatpakCacheDirectory)
    {
        string parentDirectoryPath;
        if (isLinuxFlatpak)
        {
            if (string.IsNullOrWhiteSpace(flatpakCacheDirectory))
            {
                throw new InvalidOperationException(
                    "A Flatpak update requires the XDG_CACHE_HOME environment variable for host-visible staging.");
            }

            parentDirectoryPath = Path.GetFullPath(flatpakCacheDirectory);
            Directory.CreateDirectory(parentDirectoryPath);
        }
        else
        {
            parentDirectoryPath = Path.GetTempPath();
        }

        return Directory.CreateDirectory(
                Path.Combine(parentDirectoryPath, $"StageKit.Updatum-{Guid.NewGuid():N}"))
            .FullName;
    }

    internal static LinuxPackageInstallCommand CreateLinuxPackageInstallCommand(
        string filePath,
        LinuxPackageManager packageManager,
        FlatpakInstallationScope flatpakInstallationScope)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var packagingType = GetPackagingTypeForFile(filePath, OSPlatform.Linux);
        if (packagingType is ApplicationPackagingType.LinuxFlatpak)
        {
            var isSystemInstallation = flatpakInstallationScope is FlatpakInstallationScope.System;
            return new LinuxPackageInstallCommand(
                "Flatpak",
                "flatpak",
                [
                    isSystemInstallation ? "--system" : "--user",
                    "install",
                    "--or-update",
                    "--noninteractive",
                    filePath
                ],
                isSystemInstallation);
        }

        if (packagingType is ApplicationPackagingType.LinuxDeb)
        {
            return packageManager is LinuxPackageManager.Apt
                ? new LinuxPackageInstallCommand("Debian", "apt-get", ["install", "--yes", filePath], true)
                : new LinuxPackageInstallCommand("Debian", "dpkg", ["--install", filePath], true);
        }

        if (packagingType is ApplicationPackagingType.LinuxRpm)
        {
            return packageManager switch
            {
                LinuxPackageManager.Dnf5 =>
                    new LinuxPackageInstallCommand("RPM", "dnf5", ["install", "--assumeyes", filePath], true),
                LinuxPackageManager.Dnf =>
                    new LinuxPackageInstallCommand("RPM", "dnf", ["install", "--assumeyes", filePath], true),
                LinuxPackageManager.Yum =>
                    new LinuxPackageInstallCommand("RPM", "yum", ["install", "--assumeyes", filePath], true),
                LinuxPackageManager.Zypper =>
                    new LinuxPackageInstallCommand("RPM", "zypper", ["--non-interactive", "install", filePath],
                        true),
                _ => new LinuxPackageInstallCommand("RPM", "rpm", ["--upgrade", "--replacepkgs", filePath], true)
            };
        }

        if (packagingType is ApplicationPackagingType.LinuxArchPackage)
        {
            return new LinuxPackageInstallCommand(
                "Arch Linux",
                "pacman",
                ["--upgrade", "--noconfirm", filePath],
                true);
        }

        if (packagingType is ApplicationPackagingType.LinuxSnap)
        {
            return new LinuxPackageInstallCommand("Snap", "snap", ["install", "--dangerous", filePath], true);
        }

        throw new NotSupportedException($"The Linux package file '{Path.GetFileName(filePath)}' is not supported.");
    }

    internal static void EnsurePackageInstallationSucceeded(string packageType, int exitCode)
    {
        if (exitCode == 0)
        {
            return;
        }

        if (ProcessHelper.IsExitCodeElevationDenied(exitCode))
        {
            throw new IOException(
                $"{packageType} installation requires administrator privileges that were not granted " +
                $"(error code: {exitCode}).");
        }

        throw new IOException($"{packageType} installation failed with error code: {exitCode}.");
    }

    /// <summary>
    /// Runs a generated macOS installation script and waits for it to complete.
    /// </summary>
    /// <param name="scriptFilePath">The generated script to run.</param>
    /// <param name="workingDirectory">The working directory for the script process.</param>
    /// <param name="requireElevation"><c>True</c> to request administrator privileges.</param>
    /// <param name="cancellationToken">A token used to cancel the operation.</param>
    /// <returns>The script exit code.</returns>
    /// <remarks>
    /// <paramref name="workingDirectory"/> only reaches the script when <paramref name="requireElevation"/> is
    /// <c>false</c> or the process is already privileged; the elevated path launches through <c>osascript</c>.
    /// The script therefore anchors itself with its own directory.
    /// </remarks>
    private static Task<int> RunMacOSInstallScriptAsync(
        string scriptFilePath,
        string workingDirectory,
        bool requireElevation,
        CancellationToken cancellationToken)
    {
        var startInfo = ProcessHelper.CreateShellScriptProcessStartInfo(scriptFilePath, requireElevation);
        startInfo.WorkingDirectory = workingDirectory;

        return ProcessHelper.StartProcessAsync(
            startInfo,
            true,
            PackageInstallTimeoutMilliseconds,
            true,
            cancellationToken);
    }

    /// <summary>
    /// Starts an install or relaunch helper that must keep running after this process exits.
    /// </summary>
    /// <param name="startInfo">The helper start information.</param>
    /// <returns>Zero when the helper started; otherwise, a non-zero code from <see cref="ProcessHelper.StartProcess(ProcessStartInfo, bool, int)"/>.</returns>
    /// <remarks>
    /// On .NET 11 or later on Linux and macOS, the helper is started as the leader of a new session with its standard
    /// streams on the null device, so closing the launching terminal or pressing Ctrl+C there cannot interrupt an
    /// install halfway. Windows is left unchanged so batch helpers keep their console window.
    /// </remarks>
    internal static int StartUpdateHelperProcess(ProcessStartInfo startInfo)
    {
#if NET11_0_OR_GREATER
        if (!OperatingSystem.IsWindows() && !startInfo.UseShellExecute)
        {
            startInfo.StartDetached = true;
        }
#endif

        return ProcessHelper.StartProcess(startInfo);
    }

    internal static ApplicationPackagingType? GetPackagingTypeForFile(
        string filePath,
        OSPlatform? targetPlatform = null)
    {
        return ApplicationPackagingInfo.KnownPackagingTypes.Values
            .OrderBy(info => info.SupportedPlatform is null ? 1 : 0)
            .FirstOrDefault(info =>
                info.Extensions.Length > 0 &&
                (info.SupportedPlatform is null ||
                 (targetPlatform.HasValue
                     ? info.SupportedPlatform.Value.Equals(targetPlatform.Value)
                     : info.IsSupportedOnCurrentPlatform)) &&
                info.Extensions.Any(extension => AssetNameMatchesExtension(filePath, extension)))
            ?.PackagingType;
    }

    internal static void ExtractTarArchive(string archiveFilePath, string destinationDirectory)
    {
        var root = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(root);
        var prefix = Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        using var archiveStream = File.OpenRead(archiveFilePath);
        using Stream tarStream = archiveFilePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            ? new GZipStream(archiveStream, CompressionMode.Decompress)
            : archiveStream;
        using var reader = new TarReader(tarStream);
        TarEntry? entry;
        while ((entry = reader.GetNextEntry()) is not null)
        {
            if (Path.IsPathRooted(entry.Name))
            {
                throw new InvalidDataException($"Tar entry '{entry.Name}' escapes the extraction directory.");
            }

            var entryPath = Path.GetFullPath(Path.Combine(root, entry.Name));
            if (!entryPath.StartsWith(prefix, comparison) && !entryPath.Equals(root, comparison))
            {
                throw new InvalidDataException($"Tar entry '{entry.Name}' escapes the extraction directory.");
            }

            if (entry.EntryType is TarEntryType.Directory)
            {
                Directory.CreateDirectory(entryPath);
            }
            else if (entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile)
            {
                if (entryPath.Equals(root, comparison))
                {
                    throw new InvalidDataException("Tar file entry cannot replace the extraction directory.");
                }

                var parentPath = Path.GetDirectoryName(entryPath)
                                 ?? throw new InvalidDataException("Tar entry has no parent directory.");
                Directory.CreateDirectory(parentPath);
                using var output = new FileStream(entryPath, FileMode.CreateNew, FileAccess.Write);
                entry.DataStream?.CopyTo(output);
            }
            else
            {
                throw new InvalidDataException($"Unsupported tar entry type for '{entry.Name}'.");
            }
        }
    }

    internal static ApplicationPackagingType? GetInstallPackagingTypeForFile(
        string filePath,
        ApplicationPackagingType currentPackagingType,
        UpdatumWindowsExeType exeType,
        bool isWindows)
    {
        if (isWindows && filePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
            (currentPackagingType is ApplicationPackagingType.DotNetSingleFile &&
             exeType is UpdatumWindowsExeType.Auto ||
             exeType is UpdatumWindowsExeType.SingleFileApp))
        {
            return ApplicationPackagingType.DotNetSingleFile;
        }

        return GetPackagingTypeForFile(filePath, isWindows ? OSPlatform.Windows : null);
    }

    internal static string ResolveExtractedMacOSAppBundlePath(string extractionRoot)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extractionRoot);

        var appBundlePaths = Directory
            .EnumerateDirectories(extractionRoot, "*", SearchOption.TopDirectoryOnly)
            .Where(path => path.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            .Take(2)
            .ToArray();

        return appBundlePaths.Length switch
        {
            1 => appBundlePaths[0],
            0 => throw new InvalidDataException("The macOS update archive does not contain a top-level app bundle."),
            _ => throw new InvalidDataException("The macOS update archive contains multiple top-level app bundles.")
        };
    }

    private static string ResolvePackageInstallerExecutable(LinuxPackageInstallCommand command)
    {
        if (command.Executable == "flatpak" && EntryApplication.IsLinuxFlatpak)
        {
            if (HostSystem.TryFindExecutable("flatpak-spawn", out _))
            {
                return command.Executable;
            }

            throw new FileNotFoundException(
                "Flatpak host installation requires the 'flatpak-spawn' executable.",
                "flatpak-spawn");
        }

        if (HostSystem.TryFindExecutable(command.Executable, out var executablePath))
        {
            return executablePath;
        }

        if (command.Executable == "apt-get" && HostSystem.TryFindExecutable("apt", out executablePath))
        {
            return executablePath;
        }

        throw new FileNotFoundException(
            $"{command.PackageType} installation requires the '{command.Executable}' executable.",
            command.Executable);
    }

    private static async Task<FlatpakInstallationScope> GetFlatpakInstallationScopeAsync(
        string flatpakExecutable,
        CancellationToken cancellationToken)
    {
        if (!EntryApplication.IsLinuxFlatpak || string.IsNullOrWhiteSpace(EntryApplication.LinuxFlatpakId))
        {
            return FlatpakInstallationScope.User;
        }

        var applicationId = EntryApplication.LinuxFlatpakId;
        var userExitCode = await ProcessHelper.StartHostProcessAsync(
                flatpakExecutable,
                ["--user", "info", applicationId],
                waitForCompletion: true,
                waitTimeout: 30_000,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (userExitCode == 0)
        {
            return FlatpakInstallationScope.User;
        }

        var systemExitCode = await ProcessHelper.StartHostProcessAsync(
                flatpakExecutable,
                ["--system", "info", applicationId],
                waitForCompletion: true,
                waitTimeout: 30_000,
                cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        if (systemExitCode == 0)
        {
            return FlatpakInstallationScope.System;
        }

        throw new IOException(
            $"The current Flatpak installation '{applicationId}' was not found in the user or system installation.");
    }

    private static void StartUpdatedLinuxPackage(string filePath, string? runArguments)
    {
        var packagingType = GetPackagingTypeForFile(filePath);
        if (packagingType is ApplicationPackagingType.LinuxFlatpak)
        {
            var applicationId = EntryApplication.LinuxFlatpakId ?? Path.GetFileNameWithoutExtension(filePath);
            if (EntryApplication.IsLinuxFlatpak)
            {
                ProcessHelper.StartHostProcess("flatpak", CreateLinuxRelaunchArguments(applicationId, runArguments));
            }
            else if (HostSystem.TryFindExecutable("flatpak", out var flatpakExecutable))
            {
                ProcessHelper.StartHostProcess(flatpakExecutable, CreateLinuxRelaunchArguments(applicationId, runArguments));
            }

            return;
        }

        if (packagingType is ApplicationPackagingType.LinuxSnap)
        {
            var snapName = EntryApplication.LinuxSnapId ?? Path.GetFileNameWithoutExtension(filePath);
            if (HostSystem.TryFindExecutable("snap", out var snapExecutable))
            {
                ProcessHelper.StartProcess(snapExecutable, CreateLinuxRelaunchArguments(snapName, runArguments));
            }

            return;
        }

        if (!string.IsNullOrWhiteSpace(EntryApplication.ExecutablePath))
        {
            ProcessHelper.StartProcess(EntryApplication.ExecutablePath, runArguments);
        }
    }

    internal static string[] CreateLinuxRelaunchArguments(string applicationId, string? runArguments)
    {
        return ["run", applicationId, .. SplitRunArguments(runArguments)];
    }

    internal static string[] SplitRunArguments(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return [];
        }

        var arguments = new List<string>();
        var current = new StringBuilder();
        var quote = '\0';
        var started = false;
        for (var index = 0; index < commandLine.Length; index++)
        {
            var character = commandLine[index];
            if (character == '\\' && index + 1 < commandLine.Length &&
                (char.IsWhiteSpace(commandLine[index + 1]) || commandLine[index + 1] is '\\' or '"' or '\''))
            {
                current.Append(commandLine[++index]);
                started = true;
            }
            else if (character is '"' or '\'' && (quote == '\0' || quote == character))
            {
                quote = quote == '\0' ? character : '\0';
                started = true;
            }
            else if (char.IsWhiteSpace(character) && quote == '\0')
            {
                if (!started)
                {
                    continue;
                }

                arguments.Add(current.ToString());
                current.Clear();
                started = false;
            }
            else
            {
                current.Append(character);
                started = true;
            }
        }

        if (quote != '\0')
        {
            throw new ArgumentException("Run arguments contain an unmatched quote.", nameof(commandLine));
        }

        if (started)
        {
            arguments.Add(current.ToString());
        }

        return [.. arguments];
    }

    /// <summary>
    /// Downloads and installs the latest release and install for the current system.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns>A <see cref="UpdatumDownloadedAsset"/> object, otherwise returns null if failed.</returns>
    /// <exception cref="ArgumentNullException"/>
    /// <exception cref="OperationCanceledException"/>
    /// <exception cref="HttpRequestException"/>
    /// <remarks>Note this function will never return True as program is terminated to upgrade.</remarks>
    public Task<bool> DownloadAndInstallUpdateAsync(CancellationToken cancellationToken)
    {
        return DownloadAndInstallUpdateAsync(null, cancellationToken);
    }

    /// <summary>
    /// Downloads and installs a release for the current system.
    /// </summary>
    /// <param name="release">The release to download.</param>
    /// <param name="cancellationToken"></param>
    /// <returns>A <see cref="UpdatumDownloadedAsset"/> object, otherwise returns null if failed.</returns>
    /// <exception cref="ArgumentNullException"/>
    /// <exception cref="OperationCanceledException"/>
    /// <exception cref="HttpRequestException"/>
    /// <remarks>Note this function will never return True as program is terminated to upgrade.</remarks>
    public async Task<bool> DownloadAndInstallUpdateAsync(Release? release = null,
        CancellationToken cancellationToken = default)
    {
        var download = await DownloadUpdateAsync(release, cancellationToken).ConfigureAwait(false);
        if (download is null)
        {
            return false;
        }

        var installStarted = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            installStarted = await InstallUpdateAsync(download, true, null, cancellationToken).ConfigureAwait(false);
            return installStarted;
        }
        finally
        {
            if (!installStarted)
            {
                download.SafeDeleteFile();
            }
        }
    }

    /// <summary>
    /// Installs the specified downloaded update asset asynchronously, replacing the current application or its components
    /// as needed.
    /// </summary>
    /// <remarks>This method supports a variety of update asset types, including portable executables, archives,
    /// Windows installers, and Linux AppImage, Flatpak, Debian, RPM, Arch Linux, or Snap packages. The installation
    /// process may involve extracting files, running platform-specific scripts, or invoking system installers. On successful installation, the current
    /// application may be terminated and the updated version launched, depending on the parameters provided. The method is
    /// cross-platform and handles platform-specific behaviors internally. If the update cannot be installed due to an
    /// unrecognized file type, the method returns false without throwing an exception.</remarks>
    /// <param name="downloadedAsset">The downloaded update asset to install. Must reference a valid, existing file containing the update package or
    /// installer.</param>
    /// <param name="forceTerminate">true to forcefully terminate the current application after starting the update installation; otherwise, false. If
    /// set to true, the process will exit to allow the update to complete safely.</param>
    /// <param name="runArguments">Optional command-line arguments to pass when launching the updated application after installation. If null or
    /// omitted, the default launch behavior is used. If a special token is provided to suppress relaunch, the application
    /// will not be started after the update.</param>
    /// <returns>A task that represents the asynchronous installation operation. The task result is true if the update was
    /// successfully initiated; otherwise, false if the file type was not recognized or installation could not proceed.</returns>
    /// <exception cref="FileNotFoundException">Thrown if the file specified by downloadedAsset does not exist.</exception>
    /// <exception cref="NotSupportedException">Thrown if the update file type is not supported on the current operating system.</exception>
    /// <exception cref="IOException">Thrown if a native package installer fails, including denied or unsuccessful elevation.</exception>
    /// <exception cref="InvalidDataException">Thrown if a required checksum is missing or the downloaded file changed.</exception>
    /// <exception cref="InvalidOperationException">Thrown when an unexpected value is encountered for a configuration property.</exception>
    public Task<bool> InstallUpdateAsync(UpdatumDownloadedAsset downloadedAsset, bool forceTerminate = true,
        string? runArguments = null)
    {
        return InstallUpdateAsync(downloadedAsset, forceTerminate, runArguments, CancellationToken.None);
    }

    /// <summary>
    /// Installs a downloaded update asset asynchronously.
    /// </summary>
    /// <param name="downloadedAsset">The downloaded update asset to install.</param>
    /// <param name="forceTerminate">Whether to terminate the current application after starting a deferred installer.</param>
    /// <param name="runArguments">Arguments passed to the updated application, or <see cref="NoRunAfterUpgradeToken"/> to suppress relaunch.</param>
    /// <param name="cancellationToken">A token used to cancel preparation and any directly executed installer.</param>
    /// <returns><c>True</c> when installation was started successfully; otherwise, <c>false</c>.</returns>
    public async Task<bool> InstallUpdateAsync(
        UpdatumDownloadedAsset downloadedAsset,
        bool forceTerminate,
        string? runArguments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(downloadedAsset);
        if (!downloadedAsset.FileExists)
        {
            throw new FileNotFoundException("File not found", downloadedAsset.FilePath);
        }

        ThrowIfDisposed();
        using var linkedCancellationSource =
            CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCancellationSource.Token);
        var operationCancellationToken = linkedCancellationSource.Token;
        if (!await _operationGate.WaitAsync(0, operationCancellationToken).ConfigureAwait(false))
        {
            return false;
        }

        try
        {
            State = UpdatumState.InstallingUpdate;
            var expectedSha256 = downloadedAsset.ExpectedSha256;
            if (RequireAssetChecksum && expectedSha256 is null)
            {
                throw new InvalidDataException("The downloaded asset has no recorded SHA-256 checksum.");
            }

            if (expectedSha256 is not null)
            {
                await using var stream = File.OpenRead(downloadedAsset.FilePath);
                var actualHash = await SHA256.HashDataAsync(stream, operationCancellationToken).ConfigureAwait(false);
                if (!CryptographicOperations.FixedTimeEquals(Convert.FromHexString(expectedSha256), actualHash))
                {
                    throw new InvalidDataException("The downloaded asset changed after checksum verification.");
                }
            }
            return await InstallUpdateCoreAsync(downloadedAsset, forceTerminate, runArguments,
                operationCancellationToken).ConfigureAwait(false);
        }
        finally
        {
            State = UpdatumState.None;
            _operationGate.Release();
        }
    }

    internal virtual Task<bool> InstallUpdateCoreAsync(
        UpdatumDownloadedAsset downloadedAsset,
        bool forceTerminate,
        string? runArguments,
        CancellationToken cancellationToken)
    {
        var filePath = downloadedAsset.FilePath;
        var fileName = Path.GetFileName(filePath);
        var fileNameNoExt = Path.GetFileNameWithoutExtension(filePath);
        var fileExtension = Path.GetExtension(fileName);

        var tmpPath = Path.GetTempPath();
        var installWorkspacePath = Directory.CreateTempSubdirectory("StageKit.Updatum.Install-").FullName;
        var currentVersion = EntryApplication.AssemblyVersion ?? CurrentVersion;
        var newVersionStr = downloadedAsset.TagVersionStr;

        string? activeScriptFilePath = null;
        const string windowsValuesMarker = "REM StageKit.Updatum.WindowsValues";
        var windowsValues = new List<KeyValuePair<string, string?>>();
        void WriteWindowsValue(string name, string? value)
        {
            windowsValues.Add(new KeyValuePair<string, string?>(name, value));
        }

        void CompleteWindowsScript(string scriptFilePath)
        {
            using var valueWriter = new StringWriter { NewLine = "\r\n" };
            UpdatumInstallScript.WriteWindowsValues(valueWriter, scriptFilePath, windowsValues);
            var script = File.ReadAllText(scriptFilePath);
            if (!script.Contains(windowsValuesMarker, StringComparison.Ordinal))
            {
                throw new InvalidDataException("The Windows script is missing its value loader.");
            }

            File.WriteAllText(scriptFilePath,
                script.Replace(windowsValuesMarker, valueWriter.ToString().TrimEnd('\r', '\n'), StringComparison.Ordinal),
                new UTF8Encoding(false));
        }

        ShellScriptFile CreateScriptFile(out string scriptFilePath)
        {
            var script = new ShellScriptFile(deleteOnDispose: false);
            scriptFilePath = script.FilePath;
            activeScriptFilePath = scriptFilePath;
            windowsValues.Clear();
            return script;
        }

        // *************
        // ** Windows **
        // *************
        void WriteWindowsScriptHeader(TextWriter writer)
        {
            writer.WriteLine("setlocal disabledelayedexpansion");
            writer.WriteLine("cd /d \"%~dp0\"");
            writer.WriteLine(windowsValuesMarker);
            writer.WriteLine();

            foreach (var pair in EntryApplication.GetApplicationInfoDict())
            {
                WriteWindowsValue(pair.Key, pair.Value);
            }

            WriteWindowsValue("oldVersion", EntryApplication.AssemblyVersionString);
            WriteWindowsValue("newVersion", newVersionStr);
            WriteWindowsValue("DOWNLOAD_FILEPATH", downloadedAsset.FilePath);
            WriteWindowsValue("DOWNLOAD_WORKSPACE_PATH", downloadedAsset.TemporaryDirectoryPath);
            WriteWindowsValue("INSTALL_WORKSPACE_PATH", installWorkspacePath);
            WriteWindowsValue("FILEPATH", filePath);
            WriteWindowsValue("RUN_AFTER_UPGRADE",
                (runArguments != NoRunAfterUpgradeToken).ToString());
            WriteWindowsValue("RUN_ARGUMENTS", runArguments);
            WriteWindowsValue("INSTALLER_ARGUMENTS", InstallUpdateWindowsInstallerArguments);
            WriteWindowsValue("DOTNET_HOST_PATH", Environment.ProcessPath);
            WriteWindowsValue("ASSEMBLY_EXE_NAME", $"{EntryApplication.AssemblyName}.exe");
            writer.WriteLine("echo(!AssemblyName! v!oldVersion! ^> !newVersion! updater script");
            writer.WriteLine();
        }
        void WriteWindowsScriptFileValidation(TextWriter writer)
        {
            // Downloaded file path verification
            writer.WriteLine("if not exist \"!DOWNLOAD_FILEPATH!\" (");
            writer.WriteLine("  echo - Error: The expected downloaded file does not exist");
            writer.WriteLine("  goto :ScriptFailed");
            writer.WriteLine(')');
            writer.WriteLine("if not exist \"!FILEPATH!\" (");
            writer.WriteLine("  echo - Error: The expected filepath does not exist");
            writer.WriteLine("  goto :ScriptFailed");
            writer.WriteLine(')');
            writer.WriteLine();
        }

        void WriteWindowsScriptKillInstances(TextWriter writer)
        {
            var killCommands = new List<string>(2);

            if (EntryApplication.IsRunningFromDotNetProcess)
            {
                // Dangerous if script run again latter.
                //writer.WriteLine($"taskkill /pid {Environment.ProcessId} /f /t >nul 2>&1");
            }
            else if (!string.IsNullOrWhiteSpace(EntryApplication.ProcessName))
            {
                // taskkill /IM only matches the image name with its extension.

            }

            if (!string.IsNullOrWhiteSpace(EntryApplication.AssemblyName))
            {
                var name = $"{EntryApplication.AssemblyName}.exe";
                if (killCommands.Count == 0 ||
                    !string.Equals(EntryApplication.ProcessNameWithExtension, name, StringComparison.OrdinalIgnoreCase))
                {
                    killCommands.Add($"taskkill /IM \"!ASSEMBLY_EXE_NAME!\" /T >nul 2>&1");
                }
            }

            if (killCommands.Count > 0)
            {
                // Kill processes
                writer.WriteLine("echo \"- Killing processes\"");
                writer.WriteLine("timeout /t 1 /NOBREAK");
                writer.WriteLine();

                foreach (var killCommand in killCommands)
                {
                    writer.WriteLine(killCommand);
                }

                writer.WriteLine("timeout /t 2 /NOBREAK");

                foreach (var killCommand in killCommands)
                {
                    writer.WriteLine($"{killCommand} /F");
                }

                writer.WriteLine(" REM IM - Image name (process filename)");
                writer.WriteLine(" REM /F - Forceful termination (without this, it tries graceful first)");
                writer.WriteLine(" REM /T - Terminate child processes");
                writer.WriteLine("timeout /t 1 /NOBREAK");
                writer.WriteLine();
            }
        }

        void WriteWindowsScriptInjectCustomScript(TextWriter writer)
        {
            if (!string.IsNullOrWhiteSpace(InstallUpdateInjectCustomScript))
            {
                writer.WriteLine("REM Custom script provided by the author.");
                writer.WriteLine(InstallUpdateInjectCustomScript);
                writer.WriteLine("REM End of custom script provided by the author.");
                writer.WriteLine();
            }
        }

        void WriteWindowsScriptEnd(TextWriter writer)
        {
            writer.WriteLine("echo - Removing temp source files");
            writer.WriteLine("del /F /Q \"%~f0.data-*\" >nul 2>&1");
            writer.WriteLine("call :DeleteIfSafe DOWNLOAD_FILEPATH");
            writer.WriteLine("call :DeleteIfSafe FILEPATH");
            writer.WriteLine(
                "if defined INSTALL_WORKSPACE_PATH if exist \"!INSTALL_WORKSPACE_PATH!\" rmdir /S /Q \"!INSTALL_WORKSPACE_PATH!\"");
            writer.WriteLine(
                "if defined DOWNLOAD_WORKSPACE_PATH if exist \"!DOWNLOAD_WORKSPACE_PATH!\" rmdir /S /Q \"!DOWNLOAD_WORKSPACE_PATH!\"");
            writer.WriteLine();


            writer.WriteLine($"if \"!{nameof(EntryApplication.AssemblyConfiguration)}!\"==\"Release\" (");
            writer.WriteLine("  start \"\" /b cmd /c \"timeout /t 1 >nul & del /F /Q \"\"%~f0\"\" >nul 2>&1\"");
            writer.WriteLine(")");
            writer.WriteLine();

            writer.WriteLine("endlocal");
            writer.WriteLine("echo - Completed");
            writer.WriteLine("REM End of script");
            writer.WriteLine("exit /b 0");
            writer.WriteLine();
            writer.WriteLine(":ScriptFailed");
            writer.WriteLine("del /F /Q \"%~f0.data-*\" >nul 2>&1");
            writer.WriteLine("exit /b 1");
            writer.WriteLine();

            writer.WriteLine("REM ----------------------------------------");
            writer.WriteLine("REM Usage:");
            writer.WriteLine("REM   call :DeleteIfSafe DOWNLOAD_FILEPATH");
            writer.WriteLine("REM Returns:");
            writer.WriteLine("REM   0 = deleted OR not found");
            writer.WriteLine("REM   1 = unsafe path OR failed to delete");
            writer.WriteLine("REM ----------------------------------------");
            writer.WriteLine(":DeleteIfSafe");
            writer.WriteLine("setlocal EnableExtensions EnableDelayedExpansion");
            writer.WriteLine("set \"FILE=!%~1!\"");
            writer.WriteLine("set \"MSG=%~2\"");
            writer.WriteLine();
            writer.WriteLine("if defined MSG echo(!MSG!");
            writer.WriteLine();
            writer.WriteLine("REM Safety: empty");
            writer.WriteLine("if not defined FILE (");
            writer.WriteLine("  echo(  [SKIP] Empty path");
            writer.WriteLine("  exit /b 1");
            writer.WriteLine(")");
            writer.WriteLine();
            writer.WriteLine("REM Safety: \"\\\"");
            writer.WriteLine("if \"!FILE!\"==\"\\\" (");
            writer.WriteLine("  echo(  [SKIP] Unsafe path: \"\\\"");
            writer.WriteLine("  exit /b 1");
            writer.WriteLine(")");
            writer.WriteLine();
            writer.WriteLine("REM Safety: block drive root like C:\\, D:\\");
            writer.WriteLine("if \"!FILE:~1,2!\"==\":\\\" if \"!FILE:~3!\"==\"\" (");
            writer.WriteLine("  echo(  [SKIP] Unsafe path: drive root \"!FILE!\"");
            writer.WriteLine("  exit /b 1");
            writer.WriteLine(")");
            writer.WriteLine();
            writer.WriteLine("REM Not found = not an error (change to exit /b 1 if you prefer)");
            writer.WriteLine("if not exist \"!FILE!\" (");
            writer.WriteLine("  REM echo(  [SKIP] Not found \"!FILE!\"");
            writer.WriteLine("  exit /b 0");
            writer.WriteLine(")");
            writer.WriteLine();
            writer.WriteLine("del /F /Q \"!FILE!\" >nul 2>&1");
            writer.WriteLine(" REM /F - Force deleting of read-only files.");
            writer.WriteLine(" REM /Q - Quiet mode, do not ask if ok to delete on global wildcard.");
            writer.WriteLine();
            writer.WriteLine("if exist \"!FILE!\" (");
            writer.WriteLine("  echo(  [FAIL] Could not delete \"!FILE!\"");
            writer.WriteLine("  exit /b 1");
            writer.WriteLine(")");
            writer.WriteLine();
            writer.WriteLine("echo(  [OK] Deleted \"!FILE!\"");
            writer.WriteLine("exit /b 0");
            writer.WriteLine("REM End of :DeleteIfSafe subroutine");
        }

        // ***********
        // ** Linux **
        // ***********
        void WriteLinuxScriptHeader(TextWriter writer)
        {
            writer.WriteLine(
                $"# Autogenerated by {nameof(UpdatumManager)} v{LibraryVersion.ToString(3)} [{DateTime.Now}]");
            writer.WriteLine("# Application upgrade script");
            UpdatumInstallScript.WriteBashUpdaterMessage(writer, EntryApplication.AssemblyName, currentVersion, newVersionStr);
            writer.WriteLine("cd \"$(dirname \"$0\")\"");
            writer.WriteLine();

            // Set EntryApplication variables
            writer.WriteLine($"# {nameof(EntryApplication)} variables");
            var info = EntryApplication.GetApplicationInfoDict();
            foreach (var kp in info)
            {
                writer.WriteLine($"{kp.Key}={kp.Value.QuoteBashAnsiCString()}");
            }

            writer.WriteLine();

            // Set variables
            writer.WriteLine("# Variables");
            writer.WriteLine($"oldVersion={EntryApplication.AssemblyVersionString.QuoteBashAnsiCString()}");
            writer.WriteLine($"newVersion={newVersionStr.QuoteBashAnsiCString()}");
            writer.WriteLine($"DOWNLOAD_FILEPATH={downloadedAsset.FilePath.QuoteBashAnsiCString()}");
            writer.WriteLine(
                $"DOWNLOAD_WORKSPACE_PATH={downloadedAsset.TemporaryDirectoryPath.QuoteBashAnsiCString()}");
            writer.WriteLine($"INSTALL_WORKSPACE_PATH={installWorkspacePath.QuoteBashAnsiCString()}");
            writer.WriteLine($"FILEPATH={filePath.QuoteBashAnsiCString()}");
            writer.WriteLine(
                $"RUN_AFTER_UPGRADE={(runArguments != NoRunAfterUpgradeToken).ToString().QuoteBashAnsiCString()}");
            writer.WriteLine($"RUN_ARGUMENTS=({string.Join(" ", SplitRunArguments(runArguments).Select(argument => argument.QuoteBashAnsiCString()))})");
            writer.WriteLine($"DOTNET_HOST_PATH={Environment.ProcessPath.QuoteBashAnsiCString()}");
            writer.WriteLine();

            // Functions
            writer.WriteLine("# ----------------------------------------");
            writer.WriteLine("# Usage:");
            writer.WriteLine("#   delete_if_safe \"/path/to/file.tmp\" \"Removing temp file\"");
            writer.WriteLine("# Returns:");
            writer.WriteLine("#   0 = deleted OR not found");
            writer.WriteLine("#   1 = unsafe path OR failed to delete");
            writer.WriteLine("# ----------------------------------------");
            writer.WriteLine("delete_if_safe() {");
            writer.WriteLine("  local FILE=\"${1-}\"");
            writer.WriteLine("  local MSG=\"${2-}\"");
            writer.WriteLine();
            writer.WriteLine("  # Print message");
            writer.WriteLine("  if [[ -n \"$MSG\" ]]; then");
            writer.WriteLine("    echo \"$MSG\"");
            writer.WriteLine("  fi");
            writer.WriteLine();
            writer.WriteLine("  # Safety: empty");
            writer.WriteLine("  if [[ -z \"$FILE\" ]]; then");
            writer.WriteLine("    echo \"  [SKIP] Empty path\"");
            writer.WriteLine("    return 1");
            writer.WriteLine("  fi");
            writer.WriteLine();
            writer.WriteLine("  # Safety: root");
            writer.WriteLine("  if [[ \"$FILE\" == \"/\" ]]; then");
            writer.WriteLine("    echo \"  [SKIP] Unsafe path: \\\"/\\\"\"");
            writer.WriteLine("    return 1");
            writer.WriteLine("  fi");
            writer.WriteLine();
            writer.WriteLine("  # Safety: also block \".\" and \"..\" (optional but sensible)");
            writer.WriteLine("  if [[ \"$FILE\" == \".\" || \"$FILE\" == \"..\" ]]; then");
            writer.WriteLine("    echo \"  [SKIP] Unsafe path: \\\"$FILE\\\"\"");
            writer.WriteLine("    return 1");
            writer.WriteLine("  fi");
            writer.WriteLine();
            writer.WriteLine("  # Not found = not an error");
            writer.WriteLine("  if [[ ! -e \"$FILE\" ]]; then");
            writer.WriteLine("    # echo \"  [SKIP] Not found \\\"$FILE\\\"\"");
            writer.WriteLine("    return 0");
            writer.WriteLine("  fi");
            writer.WriteLine();
            writer.WriteLine("  # Delete (force, no prompt)");
            writer.WriteLine("  rm -f -- \"$FILE\" 2>/dev/null");
            writer.WriteLine();
            writer.WriteLine("  # Verify");
            writer.WriteLine("  if [[ -e \"$FILE\" ]]; then");
            writer.WriteLine("    echo \"  [FAIL] Could not delete \\\"$FILE\\\"\"");
            writer.WriteLine("    return 1");
            writer.WriteLine("  fi");
            writer.WriteLine();
            writer.WriteLine("  echo \"  [OK] Deleted \\\"$FILE\\\"\"");
            writer.WriteLine("  return 0");
            writer.WriteLine("}");
            writer.WriteLine("# End of delete_if_safe()");
            writer.WriteLine();
        }

        void WriteLinuxScriptKillInstances(TextWriter writer)
        {
            var killCommands = new List<string>(2);
            if (EntryApplication.IsRunningFromDotNetProcess)
            {
                if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(EntryApplication.AssemblyLocation))
                {
                    UpdatumInstallScript.WriteLinuxKillDotNetAssemblyFunction(writer);
                    killCommands.Add($"kill_dotnet_assembly $SIGNAL {EntryApplication.AssemblyLocation.QuoteBashAnsiCString()}");
                }
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(EntryApplication.ProcessName))
                {
                    killCommands.Add($"{UpdatumInstallScript.KillByNameFunction} $SIGNAL {EntryApplication.ProcessName.QuoteBashAnsiCString()}");
                }

                if (!string.IsNullOrWhiteSpace(EntryApplication.AssemblyName) &&
                    EntryApplication.ProcessName != EntryApplication.AssemblyName)
                {
                    killCommands.Add($"{UpdatumInstallScript.KillByNameFunction} $SIGNAL {EntryApplication.AssemblyName.QuoteBashAnsiCString()}");
                }
            }

            if (killCommands.Count > 0)
            {
                // Kill processes
                writer.WriteLine("echo \"- Killing processes\"");
                UpdatumInstallScript.WriteUnixKillByNameFunction(writer);
                writer.WriteLine("sleep 0.5");
                writer.WriteLine();

                writer.WriteLine("SIGNAL=TERM");
                foreach (var killCommand in killCommands)
                {
                    writer.WriteLine($"{killCommand} || true");
                }

                writer.WriteLine("sleep 2");
                writer.WriteLine("SIGNAL=KILL");
                foreach (var killCommand in killCommands)
                {
                    writer.WriteLine($"{killCommand} || true");
                }

                writer.WriteLine("sleep 0.5");
                writer.WriteLine();
            }
        }

        void WriteLinuxScriptInjectCustomScript(TextWriter writer)
        {
            if (!string.IsNullOrWhiteSpace(InstallUpdateInjectCustomScript))
            {
                writer.WriteLine("# Custom script provided by the author.");
                // Ensure only LF is used on Linux
                writer.WriteLine(InstallUpdateInjectCustomScript.Replace("\r\n", "\n").Replace("\r", "\n"));
                writer.WriteLine("# End of custom script provided by the author.");
                writer.WriteLine();
            }
        }

        void WriteLinuxScriptEnd(TextWriter writer)
        {
            writer.WriteLine("echo \"- Removing temp source files\"");

            writer.WriteLine("delete_if_safe \"$DOWNLOAD_FILEPATH\"");
            writer.WriteLine("delete_if_safe \"$FILEPATH\"");
            writer.WriteLine(
                "[[ -n \"$INSTALL_WORKSPACE_PATH\" && \"$INSTALL_WORKSPACE_PATH\" != \"/\" ]] && rm -rf -- \"$INSTALL_WORKSPACE_PATH\"");
            writer.WriteLine(
                "[[ -n \"$DOWNLOAD_WORKSPACE_PATH\" && \"$DOWNLOAD_WORKSPACE_PATH\" != \"/\" ]] && rm -rf -- \"$DOWNLOAD_WORKSPACE_PATH\"");
            writer.WriteLine();

            writer.WriteLine($"if [ \"${nameof(EntryApplication.AssemblyConfiguration)}\" = \"Release\" ]; then");
            writer.WriteLine("  delete_if_safe \"$0\" \"- Removing self\"");
            writer.WriteLine("fi");
            writer.WriteLine();


            writer.WriteLine("echo \"- Completed\"");
            writer.WriteLine("# End of script");
        }

        return Task.Run(async () =>
        {
            var cleanupTransferredToScript = false;
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                ///////////////////////////////////////////////////////////
                // This can be a portable, app or single file executable //
                // If single file extract it and use it instead          //
                ///////////////////////////////////////////////////////////
                var isZipArchive = fileExtension.Equals(".zip", StringComparison.OrdinalIgnoreCase);
                var isTarArchive = filePath.EndsWith(".tar", StringComparison.OrdinalIgnoreCase) ||
                    filePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase);
                if (isZipArchive || isTarArchive)
                {
                    var extractDirectoryPath = Path.Combine(installWorkspacePath, $"extracted-{Guid.NewGuid():N}");
                    string? extractedSingleFile = null;
                    if (isZipArchive)
                    {
                        using var archive = ZipFile.OpenRead(filePath);
                        if (archive.Entries.Count == 0)
                        {
                            return false;
                        }

                        if (archive.Entries.Count == 1 && archive.Entries[0].IsFile())
                        {
                            var entry = archive.Entries[0];
                            extractedSingleFile = Path.Combine(installWorkspacePath, entry.Name);
                            entry.ExtractToFile(extractedSingleFile, false);
                        }
                        else
                        {
                            Directory.CreateDirectory(extractDirectoryPath);
                            archive.ExtractToDirectory(extractDirectoryPath, false);
                        }
                    }
                    else
                    {
                        Directory.CreateDirectory(extractDirectoryPath);
                        ExtractTarArchive(filePath, extractDirectoryPath);
                        var topLevelEntries = Directory.EnumerateFileSystemEntries(extractDirectoryPath).Take(2).ToArray();
                        if (topLevelEntries.Length == 0)
                        {
                            return false;
                        }

                        if (topLevelEntries.Length == 1 && File.Exists(topLevelEntries[0]))
                        {
                            extractedSingleFile = topLevelEntries[0];
                        }
                    }

                    if (extractedSingleFile is not null)
                    {
                        filePath = extractedSingleFile;
                        fileName = Path.GetFileName(filePath);
                        fileNameNoExt = Path.GetFileNameWithoutExtension(filePath);
                        fileExtension = Path.GetExtension(fileName);
                    }
                    else
                    {                        var sourceDirectoryPath = extractDirectoryPath;
                        var targetDirectoryPath = EntryApplication.BaseDirectory;
                        var currentExecutablePath = EntryApplication.ExecutablePath;
                        var newExecutingFilePath = currentExecutablePath;
                        var currentMacOSAppBundlePath = OperatingSystem.IsMacOS()
                            ? EntryApplication.MacOSAppBundlePath
                            : null;
                        var isMacOSAppBundleUpdate = !string.IsNullOrWhiteSpace(currentMacOSAppBundlePath);

                        if (isMacOSAppBundleUpdate)
                        {
                            sourceDirectoryPath = ResolveExtractedMacOSAppBundlePath(extractDirectoryPath);
                            targetDirectoryPath = currentMacOSAppBundlePath;
                            currentExecutablePath = currentMacOSAppBundlePath;
                            newExecutingFilePath = currentMacOSAppBundlePath;
                        }

                        if (string.IsNullOrWhiteSpace(targetDirectoryPath))
                        {
                            targetDirectoryPath = Path.Combine(Utilities.CommonDefaultApplicationDirectory,
                                !string.IsNullOrWhiteSpace(InstallUpdateSingleFileExecutableName)
                                    ? string.Format(InstallUpdateSingleFileExecutableName, newVersionStr)
                                    : EntryApplication.AssemblyName
                                      ?? Path.GetFileNameWithoutExtension(EntryApplication.ExecutableName)
                                      ?? fileNameNoExt);
                        }

                        var di = new DirectoryInfo(targetDirectoryPath);
                        var replacementParentPath = di.Parent?.FullName
                                                    ?? throw new InvalidOperationException(
                                                        "The application directory cannot be a filesystem root.");
                        var replacementId = Guid.NewGuid().ToString("N");
                        var stagedDirectoryPath = Path.Combine(replacementParentPath,
                            $".{di.Name}.updatum-new-{replacementId}");
                        var backupDirectoryPath = Path.Combine(replacementParentPath,
                            $".{di.Name}.updatum-backup-{replacementId}");

                        if (OperatingSystem.IsWindows())
                        {
                            string upgradeScriptFilePath;
                            using (var writer = CreateScriptFile(out upgradeScriptFilePath))
                            {
                                WriteWindowsScriptHeader(writer);

                                WriteWindowsValue("SOURCE_PATH", sourceDirectoryPath);
                                WriteWindowsValue("DEST_PATH", targetDirectoryPath);
                                WriteWindowsValue("STAGED_PATH", stagedDirectoryPath);
                                WriteWindowsValue("BACKUP_PATH", backupDirectoryPath);
                                writer.WriteLine();

                                // Source path verification
                                writer.WriteLine("if not exist \"!SOURCE_PATH!\" (");
                                writer.WriteLine("  echo - Error: Source path does not exist");
                                writer.WriteLine("  goto :ScriptFailed");
                                writer.WriteLine(')');
                                writer.WriteLine();

                                if (forceTerminate)
                                {
                                    WriteWindowsScriptKillInstances(writer);
                                }

                                UpdatumInstallScript.WriteWindowsDirectoryReplacement(writer);

                                // Replace folder name with the new version name when required
                                if (Version.TryParse(newVersionStr, out var newVersion) &&
                                    !currentVersion.Equals(newVersion))
                                {
                                    var newDirectoryName = SanitizeDirectoryNameWithVersion(di.Name, newVersionStr);
                                    if (di.Name != newDirectoryName)
                                    {
                                        var parent = di.Parent;
                                        if (parent is not null)
                                        {
                                            writer.WriteLine("echo - Directory is able to rename version name");
                                            var newTargetDirectoryPath =
                                                Path.Combine(parent.FullName, newDirectoryName);
                                            WriteWindowsValue("NEW_DEST_PATH", newTargetDirectoryPath);
                                            if (!string.IsNullOrWhiteSpace(newExecutingFilePath))
                                            {
                                                newExecutingFilePath =
                                                    newExecutingFilePath.Replace(di.FullName, newTargetDirectoryPath);
                                                WriteWindowsValue("NEW_EXECUTABLE_PATH", newExecutingFilePath);
                                            }
                                            writer.WriteLine(
                                                $"if exist \"!NEW_DEST_PATH!\" (");
                                            writer.WriteLine(
                                                "  echo - Could not rename directory: target already exists");
                                            writer.WriteLine(") else (");
                                            writer.WriteLine("  echo - Attempt to rename directory");
                                            writer.WriteLine(
                                                $"  move /Y \"!DEST_PATH!\" \"!NEW_DEST_PATH!\" >nul");
                                            writer.WriteLine("  if errorlevel 1 (");
                                            writer.WriteLine(
                                                "    echo - Could not rename directory; continuing with the original path");
                                            writer.WriteLine("  ) else (");
                                            writer.WriteLine(
                                                $"    set \"{nameof(EntryApplication.BaseDirectory)}=!NEW_DEST_PATH!\"");
                                            writer.WriteLine(
                                                $"    set \"DEST_PATH=!{nameof(EntryApplication.BaseDirectory)}!\"");

                                            if (!string.IsNullOrWhiteSpace(newExecutingFilePath))
                                            {
                                                writer.WriteLine(
                                                    $"    set \"{nameof(EntryApplication.ExecutablePath)}=!NEW_EXECUTABLE_PATH!\"");
                                            }

                                            writer.WriteLine("  )");
                                            writer.WriteLine(")");
                                            writer.WriteLine();
                                        }
                                    }
                                }

                                WriteWindowsScriptInjectCustomScript(writer);

                                writer.WriteLine(
                                    $"if not \"!{nameof(EntryApplication.ExecutablePath)}!\"==\"\" if /I \"!RUN_AFTER_UPGRADE!\"==\"True\" (");
                                writer.WriteLine($"  echo - Execute the upgraded application");
                                writer.WriteLine($"  if exist \"!{nameof(EntryApplication.ExecutablePath)}!\" (");
                                writer.WriteLine(EntryApplication.IsRunningFromDotNetProcess
                                    ? $"    start \"\" \"!DOTNET_HOST_PATH!\" \"!{nameof(EntryApplication.ExecutablePath)}!\" !RUN_ARGUMENTS!"
                                    : $"    start \"\" \"!{nameof(EntryApplication.ExecutablePath)}!\" !RUN_ARGUMENTS!");
                                writer.WriteLine("  ) else (");
                                writer.WriteLine(
                                    $"    echo File not found: !{nameof(EntryApplication.ExecutablePath)}!, not executing!");
                                writer.WriteLine("  )");
                                writer.WriteLine(") else (");
                                writer.WriteLine(
                                    "  echo - Skip execution of application, by the configuration or unable to locate the entry point");
                                writer.WriteLine(")");

                                writer.WriteLine();

                                WriteWindowsScriptEnd(writer);
                            }

                            CompleteWindowsScript(upgradeScriptFilePath);
                            cancellationToken.ThrowIfCancellationRequested();
                            await RaiseInstallUpdateCompletedAsync(downloadedAsset, forceTerminate, cancellationToken).ConfigureAwait(false);

                            var startInfo = ProcessHelper.CreateShellScriptProcessStartInfo(upgradeScriptFilePath);
                            startInfo.WorkingDirectory = tmpPath;
                            var result = StartUpdateHelperProcess(startInfo);

                            if (result != 0)
                            {
                                return false;
                            }

                            cleanupTransferredToScript = true;
                        }
                        else // Linux or macOS
                        {
                            string upgradeScriptFilePath;
                            using (var writer = CreateScriptFile(out upgradeScriptFilePath))
                            {
                                WriteLinuxScriptHeader(writer);
                                writer.WriteLine($"SOURCE_PATH={sourceDirectoryPath.QuoteBashAnsiCString()}");
                                writer.WriteLine($"DEST_PATH={targetDirectoryPath.QuoteBashAnsiCString()}");
                                writer.WriteLine($"STAGED_PATH={stagedDirectoryPath.QuoteBashAnsiCString()}");
                                writer.WriteLine($"BACKUP_PATH={backupDirectoryPath.QuoteBashAnsiCString()}");
                                writer.WriteLine();

                                // Source path verification
                                writer.WriteLine("if [ ! -d \"$SOURCE_PATH\" ]; then");
                                writer.WriteLine("  echo \"- Error: Source path does not exist\"");
                                writer.WriteLine("  exit 1");
                                writer.WriteLine("fi");
                                writer.WriteLine();

                                if (forceTerminate)
                                {
                                    WriteLinuxScriptKillInstances(writer);
                                }


                                if (OperatingSystem.IsMacOS())
                                {
                                    writer.WriteLine("echo \"- Removing com.apple.quarantine flag\"");
                                    writer.WriteLine(
                                        "find \"$SOURCE_PATH\" -print0 | xargs -0 xattr -d com.apple.quarantine &> /dev/null || true");
                                    writer.WriteLine();

                                    if (InstallUpdateCodesignMacOSApp)
                                    {
                                        writer.WriteLine(
                                            "echo \"- Force codesign to allow the app to run directly\"");
                                        writer.WriteLine(
                                            "find \"$SOURCE_PATH\" -maxdepth 1 -type d -name \"*.app\" -print0 | xargs -0 -I {} codesign --force --deep --sign - \"{}\" || true");
                                        writer.WriteLine();
                                    }
                                }

                                UpdatumInstallScript.WriteUnixDirectoryReplacement(writer);


                                // Replace folder name with the new version name when required
                                if (Version.TryParse(newVersionStr, out var newVersion) &&
                                    !currentVersion.Equals(newVersion))
                                {
                                    var newDirectoryName = SanitizeDirectoryNameWithVersion(di.Name, newVersionStr);
                                    if (di.Name != newDirectoryName)
                                    {
                                        var parent = di.Parent;
                                        if (parent is not null)
                                        {
                                            writer.WriteLine("echo \"- Directory is able to rename version name\"");
                                            var newTargetDirectoryPath =
                                                Path.Combine(parent.FullName, newDirectoryName);
                                            if (!string.IsNullOrWhiteSpace(newExecutingFilePath))
                                            {
                                                newExecutingFilePath =
                                                    newExecutingFilePath.Replace(di.FullName, newTargetDirectoryPath);
                                            }

                                            writer.WriteLine(
                                                $"NEW_DEST_PATH={newTargetDirectoryPath.QuoteBashAnsiCString()}");
                                            writer.WriteLine("if [[ -e \"$NEW_DEST_PATH\" ]]; then");
                                            writer.WriteLine(
                                                "  echo \"- Could not rename directory: target already exists\"");
                                            writer.WriteLine("elif mv -- \"$DEST_PATH\" \"$NEW_DEST_PATH\"; then");
                                            writer.WriteLine(
                                                $"  {nameof(EntryApplication.BaseDirectory)}=\"$NEW_DEST_PATH\"");
                                            writer.WriteLine(
                                                $"  DEST_PATH=\"${nameof(EntryApplication.BaseDirectory)}\"");

                                            if (!string.IsNullOrWhiteSpace(newExecutingFilePath))
                                            {
                                                writer.WriteLine(
                                                    $"  {nameof(EntryApplication.ExecutablePath)}={newExecutingFilePath.QuoteBashAnsiCString()}");
                                            }

                                            writer.WriteLine("else");
                                            writer.WriteLine(
                                                "  echo \"- Could not rename directory; continuing with the original path\"");
                                            writer.WriteLine("fi");
                                            writer.WriteLine();
                                        }
                                    }
                                }

                                // Custom script injection
                                WriteLinuxScriptInjectCustomScript(writer);

                                // Execute the upgraded application
                                writer.WriteLine(
                                    $"if [ -n \"${nameof(EntryApplication.ExecutablePath)}\" ] && [ \"${{RUN_AFTER_UPGRADE:-False}}\" = \"True\" ]; then");
                                if (isMacOSAppBundleUpdate)
                                {
                                    UpdatumInstallScript.WriteMacOSAppBundleLaunch(
                                        writer,
                                        $"${nameof(EntryApplication.ExecutablePath)}",
                                        "RUN_ARGUMENTS");
                                }
                                else
                                {
                                    writer.WriteLine("  echo \"- Execute the upgraded application\"");
                                    writer.WriteLine(
                                        $"  if [ -f \"${nameof(EntryApplication.ExecutablePath)}\" ]; then");
                                    if (EntryApplication.IsRunningFromDotNetProcess)
                                    {
                                        writer.WriteLine(
                                            $"    nohup \"$DOTNET_HOST_PATH\" \"${nameof(EntryApplication.ExecutablePath)}\" \"${{RUN_ARGUMENTS[@]}}\" >/dev/null 2>&1 &");
                                    }
                                    else
                                    {
                                        // Make executable if it's not
                                        writer.WriteLine(
                                            $"    chmod +x \"${nameof(EntryApplication.ExecutablePath)}\"");
                                        writer.WriteLine(
                                            $"    nohup \"${nameof(EntryApplication.ExecutablePath)}\" \"${{RUN_ARGUMENTS[@]}}\" >/dev/null 2>&1 &");
                                    }

                                    writer.WriteLine("    sleep 1"); // Let the process start
                                    writer.WriteLine("    if ps -p $! >/dev/null; then");
                                    writer.WriteLine("      echo \"- Success: Application running (PID: $!)\"");
                                    writer.WriteLine("    else");
                                    writer.WriteLine("      echo \"- Error: Process failed to start\"");
                                    writer.WriteLine("    fi");
                                    writer.WriteLine("  else");
                                    writer.WriteLine(
                                        $"    echo \"- File not found: ${nameof(EntryApplication.ExecutablePath)}, not executing!\"");
                                    writer.WriteLine("  fi");
                                }

                                writer.WriteLine("else");
                                writer.WriteLine(
                                    "  echo \"- Skip execution of application (RUN_AFTER_UPGRADE is not true).\"");
                                writer.WriteLine("fi");
                                writer.WriteLine();

                                WriteLinuxScriptEnd(writer);
                            }

                            cancellationToken.ThrowIfCancellationRequested();
                            await RaiseInstallUpdateCompletedAsync(downloadedAsset, forceTerminate, cancellationToken).ConfigureAwait(false);

                            // Execute the script
                            var startInfo = ProcessHelper.CreateShellScriptProcessStartInfo(upgradeScriptFilePath);
                            startInfo.WorkingDirectory = tmpPath;
                            var result = StartUpdateHelperProcess(startInfo);

                            if (result != 0)
                            {
                                return false;
                            }

                            cleanupTransferredToScript = true;
                        }

                        if (forceTerminate)
                        {
                            Environment.Exit(0);
                        }

                        return true;
                    }
                }

                var inferredPackageType = GetInstallPackagingTypeForFile(
                    filePath, EntryApplication.PackagingType, InstallUpdateWindowsExeType, OperatingSystem.IsWindows());

                ////////////////////////
                // Windows Installers //
                ////////////////////////
                if (OperatingSystem.IsWindows())
                {
                    var isWindowsInstaller = false;
                    if (fileExtension.Equals(".msi", StringComparison.OrdinalIgnoreCase))
                    {
                        isWindowsInstaller = true;
                    }
                    else if (fileExtension.Equals(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        switch (InstallUpdateWindowsExeType)
                        {
                            case UpdatumWindowsExeType.Auto:
                                isWindowsInstaller = Utilities.IsWindowsInstallerFile(filePath);
                                break;
                            case UpdatumWindowsExeType.Installer:
                                isWindowsInstaller = true;
                                break;
                            case UpdatumWindowsExeType.SingleFileApp:
                                break;
                            default:
                                throw new InvalidOperationException(
                                    $"Unexpected value for {nameof(InstallUpdateWindowsExeType)}: {InstallUpdateWindowsExeType}");
                        }
                    }

                    if (EntryApplication.PackagingType is ApplicationPackagingType.DotNetSingleFile &&
                        InstallUpdateWindowsExeType is UpdatumWindowsExeType.Auto ||
                        InstallUpdateWindowsExeType is UpdatumWindowsExeType.SingleFileApp)
                    {
                        isWindowsInstaller = false;
                    }

                    if (isWindowsInstaller)
                    {
                        string upgradeScriptFilePath;
                        using (var writer = CreateScriptFile(out upgradeScriptFilePath))
                        {
                            WriteWindowsScriptHeader(writer);
                            WriteWindowsScriptFileValidation(writer);
                            if (forceTerminate)
                            {
                                WriteWindowsScriptKillInstances(writer);
                            }

                            WriteWindowsScriptInjectCustomScript(writer);

                            writer.WriteLine("echo - Calling the installer");
                            UpdatumInstallScript.WriteWindowsInstallerExecution(writer);
                            writer.WriteLine(" REM /WAIT - Start application and wait for it to terminate.");
                            writer.WriteLine();

                            writer.WriteLine("if /I \"!RUN_AFTER_UPGRADE!\"==\"True\" (");
                            writer.WriteLine("  echo - Execute the upgraded application");
                            writer.WriteLine($"  if exist \"!{nameof(EntryApplication.ExecutablePath)}!\" (");
                            writer.WriteLine(
                                $"    start \"\" \"!{nameof(EntryApplication.ExecutablePath)}!\" !RUN_ARGUMENTS!");
                            writer.WriteLine("  ) else (");
                            writer.WriteLine(
                                $"    echo - File not found: \"!{nameof(EntryApplication.ExecutablePath)}!\", not executing!");
                            writer.WriteLine("  )");
                            writer.WriteLine(") else (");
                            writer.WriteLine(
                                "  echo - Skip execution of application (RUN_AFTER_UPGRADE is not true)");
                            writer.WriteLine(")");
                            writer.WriteLine();


                            WriteWindowsScriptEnd(writer);
                        }

                        CompleteWindowsScript(upgradeScriptFilePath);
                        cancellationToken.ThrowIfCancellationRequested();
                        await RaiseInstallUpdateCompletedAsync(downloadedAsset, forceTerminate, cancellationToken).ConfigureAwait(false);

                        var startInfo = ProcessHelper.CreateShellScriptProcessStartInfo(upgradeScriptFilePath);
                        startInfo.WorkingDirectory = tmpPath;
                        var result = StartUpdateHelperProcess(startInfo);

                        if (result != 0)
                        {
                            return false;
                        }

                        cleanupTransferredToScript = true;

                        if (forceTerminate)
                        {
                            Environment.Exit(0); // Exit the application to install
                        }

                        return true;
                    }
                }

                ///////////////////////////
                // macOS package formats //
                ///////////////////////////
                if (inferredPackageType is ApplicationPackagingType.MacOSPkg or ApplicationPackagingType.MacOSDmg)
                {
                    if (!OperatingSystem.IsMacOS())
                    {
                        throw new NotSupportedException($"The package '{fileName}' is only supported on macOS.");
                    }

                    var isPkgPackage = inferredPackageType is ApplicationPackagingType.MacOSPkg;

                    using var writer = ShellScriptFile.CreateTemporary(installWorkspacePath);
                    var installScriptFilePath = writer.FilePath;
                    WriteLinuxScriptHeader(writer);
                    writer.WriteLine(
                        $"CURRENT_APP_BUNDLE_PATH={EntryApplication.MacOSAppBundlePath.QuoteBashAnsiCString()}");
                    writer.WriteLine(
                        $"MACOS_CODESIGN_APP={InstallUpdateCodesignMacOSApp.ToString().QuoteBashAnsiCString()}");
                    writer.WriteLine();

                    // Mount and resolve the target before anything with side effects, so a privilege-escalation
                    // retry never runs the custom script twice.
                    if (!isPkgPackage)
                    {
                        UpdatumInstallScript.WriteMacOSDmgPreparation(writer);
                    }

                    WriteLinuxScriptInjectCustomScript(writer);

                    if (isPkgPackage)
                    {
                        UpdatumInstallScript.WriteMacOSPkgInstallation(writer);
                    }
                    else
                    {
                        UpdatumInstallScript.WriteMacOSDmgInstallation(writer);
                    }

                    writer.Flush();
                    cancellationToken.ThrowIfCancellationRequested();

                    // A PKG always installs into the system domain and needs root. A DMG only needs it when it wraps
                    // a PKG or targets a directory the user cannot write, so try unprivileged first and let the
                    // script ask for elevation.
                    var exitCode = await RunMacOSInstallScriptAsync(
                            installScriptFilePath,
                            installWorkspacePath,
                            isPkgPackage,
                            cancellationToken)
                        .ConfigureAwait(false);

                    if (!isPkgPackage && exitCode == UpdatumInstallScript.PrivilegeEscalationRequiredExitCode)
                    {
                        exitCode = await RunMacOSInstallScriptAsync(
                                installScriptFilePath,
                                installWorkspacePath,
                                true,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    EnsurePackageInstallationSucceeded(isPkgPackage ? "macOS PKG" : "macOS DMG", exitCode);

                    cancellationToken.ThrowIfCancellationRequested();
                    await RaiseInstallUpdateCompletedAsync(downloadedAsset, forceTerminate, cancellationToken).ConfigureAwait(false);
                    if (runArguments != NoRunAfterUpgradeToken)
                    {
                        if (forceTerminate)
                        {
                            var appBundlePath = EntryApplication.MacOSAppBundlePath;
                            if (string.IsNullOrWhiteSpace(appBundlePath))
                            {
                                throw new IOException(
                                    "The installed macOS application bundle path could not be determined for relaunch.");
                            }

                            var relaunchStartInfo = UpdatumInstallScript.CreateMacOSRelaunchProcessStartInfo(
                                Environment.ProcessId,
                                appBundlePath,
                                runArguments);
                            if (StartUpdateHelperProcess(relaunchStartInfo) != 0)
                            {
                                throw new IOException("The macOS application relaunch helper could not be started.");
                            }
                        }
                        else
                        {
                            EntryApplication.LaunchNewInstance(runArguments);
                        }
                    }

                    downloadedAsset.SafeDeleteFile();
                    if (forceTerminate)
                    {
                        // Environment.Exit runs neither the using above nor the finally below, and the script has
                        // already completed, so release the workspace explicitly.
                        writer.Dispose();
                        DeleteTemporaryWorkspace(installWorkspacePath);
                        Environment.Exit(0);
                    }

                    return true;
                }

                ///////////////////////////
                // Linux package formats //
                ///////////////////////////
                if (inferredPackageType
                    is ApplicationPackagingType.LinuxFlatpak
                    or ApplicationPackagingType.LinuxSnap
                    or ApplicationPackagingType.LinuxDeb
                    or ApplicationPackagingType.LinuxRpm
                    or ApplicationPackagingType.LinuxArchPackage)
                {
                    if (!OperatingSystem.IsLinux())
                    {
                        throw new NotSupportedException($"The package '{fileName}' is only supported on Linux.");
                    }

                    var flatpakInstallationScope = FlatpakInstallationScope.User;
                    string? resolvedFlatpakExecutable = null;
                    if (inferredPackageType is ApplicationPackagingType.LinuxFlatpak)
                    {
                        var initialCommand = CreateLinuxPackageInstallCommand(
                            filePath,
                            LinuxRuntime.PackageManager,
                            flatpakInstallationScope);
                        resolvedFlatpakExecutable = ResolvePackageInstallerExecutable(initialCommand);
                        flatpakInstallationScope = await GetFlatpakInstallationScopeAsync(
                                resolvedFlatpakExecutable,
                                cancellationToken)
                            .ConfigureAwait(false);
                    }

                    var installCommand = CreateLinuxPackageInstallCommand(
                        filePath,
                        LinuxRuntime.PackageManager,
                        flatpakInstallationScope);
                    var installerExecutable = resolvedFlatpakExecutable
                                              ?? ResolvePackageInstallerExecutable(installCommand);
                    var installerStartInfo = inferredPackageType is ApplicationPackagingType.LinuxFlatpak
                        ? ProcessHelper.CreateHostProcessStartInfo(
                            installerExecutable, installCommand.Arguments, installCommand.RequiresElevation)
                        : ProcessHelper.CreateProcessStartInfo(
                            installerExecutable, installCommand.Arguments, installCommand.RequiresElevation);
                    var exitCode = await ProcessHelper.StartProcessAsync(
                            installerStartInfo,
                            waitForCompletion: true,
                            waitTimeout: PackageInstallTimeoutMilliseconds,
                            cancellationToken: cancellationToken,
                            killOnCancellation: true)
                        .ConfigureAwait(false);
                    EnsurePackageInstallationSucceeded(installCommand.PackageType, exitCode);

                    cancellationToken.ThrowIfCancellationRequested();
                    await RaiseInstallUpdateCompletedAsync(downloadedAsset, forceTerminate, cancellationToken).ConfigureAwait(false);
                    if (runArguments != NoRunAfterUpgradeToken)
                    {
                        StartUpdatedLinuxPackage(filePath, runArguments);
                    }

                    downloadedAsset.SafeDeleteFile();
                    if (forceTerminate)
                    {
                        Environment.Exit(0);
                    }

                    return true;
                }

                ///////////////////////////////////////////////////////////
                // Handle single-file apps / executables for all systems //
                ///////////////////////////////////////////////////////////
                if (inferredPackageType
                    is ApplicationPackagingType.DotNetSingleFile
                    or ApplicationPackagingType.LinuxAppImage)
                {
                    if (inferredPackageType is ApplicationPackagingType.DotNetSingleFile &&
                        OperatingSystem.IsWindows() &&
                        !filePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new NotSupportedException(
                            "An extensionless single-file update is only supported on Unix systems.");
                    }

                    if (inferredPackageType is ApplicationPackagingType.DotNetSingleFile &&
                        filePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && !OperatingSystem.IsWindows())
                    {
                        throw new NotSupportedException(
                            "A Windows single-file update is only supported on Windows.");
                    }

                    if (inferredPackageType is ApplicationPackagingType.LinuxAppImage && !OperatingSystem.IsLinux())
                    {
                        throw new NotSupportedException("An AppImage update is only supported on Linux.");
                    }


                    var currentExecutablePath = EntryApplication.ExecutablePath;
                    var targetDirectoryPath = EntryApplication.BaseDirectory;

                    if (string.IsNullOrWhiteSpace(targetDirectoryPath))
                    {
                        if (OperatingSystem.IsLinux())
                        {
                            targetDirectoryPath = Utilities.LinuxDefaultApplicationDirectory;
                            Directory.CreateDirectory(targetDirectoryPath);
                        }
                        else if (OperatingSystem.IsMacOS())
                        {
                            targetDirectoryPath = Utilities.MacOSDefaultApplicationDirectory;
                        }
                        else
                        {
                            targetDirectoryPath = Utilities.CommonDefaultApplicationDirectory;
                        }
                    }

                    // By defaults uses same filename as currently downloaded
                    var targetFileName = fileNameNoExt;
                    var currentExecutableFileName = Path.GetFileName(currentExecutablePath);

                    // Infer from executing filename and use it if the first 3 characters are the same,
                    // assume it's the same base name and just change the version part
                    bool SetTargetNameFromCurrentExecutableName()
                    {
                        if (!string.IsNullOrWhiteSpace(currentExecutablePath)
                            && !string.IsNullOrWhiteSpace(currentExecutableFileName)
                            && !string.IsNullOrWhiteSpace(targetFileName)
                            && currentExecutableFileName.Length >= 3 && targetFileName.Length >= 3
                            && currentExecutableFileName[0] == targetFileName[0]
                            && currentExecutableFileName[1] == targetFileName[1]
                            && currentExecutableFileName[2] == targetFileName[2])
                        {
                            targetFileName =
                                Path.GetFileNameWithoutExtension(
                                    SanitizeFileNameWithVersion(currentExecutableFileName, newVersionStr));

                            return true;
                        }

                        return false;
                    }

                    // Custom filename
                    bool SetTargetNameWithCustomName()
                    {
                        if (!string.IsNullOrWhiteSpace(InstallUpdateSingleFileExecutableName))
                        {
                            targetFileName = string.Format(InstallUpdateSingleFileExecutableName, newVersionStr);
                            return true;
                        }

                        return false;
                    }


                    switch (InstallUpdateSingleFileExecutableNameStrategy)
                    {
                        case UpdatumSingleFileExecutableNameStrategy.EntryApplicationName:
                            if (!SetTargetNameFromCurrentExecutableName())
                            {
                                SetTargetNameWithCustomName();
                            }

                            break;
                        case UpdatumSingleFileExecutableNameStrategy.CustomName:
                            if (!SetTargetNameWithCustomName())
                            {
                                SetTargetNameFromCurrentExecutableName();
                            }

                            break;
                        case UpdatumSingleFileExecutableNameStrategy.DownloadName:
                            // Default behavior, already filled as, do nothing
                            break;
                        default:
                            throw new InvalidOperationException(
                                $"Unexpected value for {nameof(InstallUpdateSingleFileExecutableNameStrategy)}: {InstallUpdateSingleFileExecutableNameStrategy}");
                    }

                    var targetFilePath = Path.Combine(targetDirectoryPath, $"{targetFileName}{fileExtension}");
                    var currentFilePath = string.IsNullOrWhiteSpace(currentExecutablePath)
                        ? targetFilePath
                        : currentExecutablePath;
                    var replacementId = Guid.NewGuid().ToString("N");
                    var stagedFilePath = Path.Combine(targetDirectoryPath,
                        $".{Path.GetFileName(targetFilePath)}.updatum-new-{replacementId}");
                    var backupFilePath = Path.Combine(targetDirectoryPath,
                        $".{Path.GetFileName(currentFilePath)}.updatum-backup-{replacementId}");

                    /*File.Move(filePath, targetFilePath, true);

                    if (currentExecutablePath != targetFilePath
                        && !string.IsNullOrWhiteSpace(currentExecutablePath)
                        && File.Exists(currentExecutablePath))
                    {
                        try
                        {
                            File.Delete(currentExecutablePath);
                        }
                        catch
                        {
                            // ignored
                        }
                    }

                    // Set executable permissions for non-windows systems
                    if (!OperatingSystem.IsWindows())
                    {
                        // 755 permissions
                        File.SetUnixFileMode(targetFilePath, Utilities.Unix755FileMode);
                    }

                    InstallUpdateCompleted?.Invoke(this, downloadedAsset);

                    // Execute the new file
                    if (runArguments != NoRunAfterUpgradeToken) Utilities.StartProcess(targetFilePath, runArguments);

                    // Exit the application
                    if (forceTerminate) Environment.Exit(0);
                    */

                    // New WITH script
                    if (OperatingSystem.IsWindows())
                    {
                        string upgradeScriptFilePath;
                        using (var writer = CreateScriptFile(out upgradeScriptFilePath))
                        {
                            WriteWindowsScriptHeader(writer);
                            WriteWindowsValue("SOURCE_FILEPATH", filePath);
                            WriteWindowsValue("CURRENT_FILEPATH", currentFilePath);
                            WriteWindowsValue("TARGET_FILEPATH", targetFilePath);
                            WriteWindowsValue("STAGED_FILEPATH", stagedFilePath);
                            WriteWindowsValue("BACKUP_FILEPATH", backupFilePath);
                            writer.WriteLine();

                            // Source path verification
                            writer.WriteLine("if not exist \"!SOURCE_FILEPATH!\" (");
                            writer.WriteLine("  echo - Error: Source file does not exist");
                            writer.WriteLine("  goto :ScriptFailed");
                            writer.WriteLine(')');
                            writer.WriteLine();

                            if (forceTerminate)
                            {
                                WriteWindowsScriptKillInstances(writer);
                            }

                            WriteWindowsScriptInjectCustomScript(writer);
                            UpdatumInstallScript.WriteWindowsFileReplacement(writer);
                            writer.WriteLine();

                            writer.WriteLine($"if /I \"!RUN_AFTER_UPGRADE!\"==\"True\" (");
                            writer.WriteLine($"  echo - Execute the upgraded application");
                            writer.WriteLine($"  if exist \"!TARGET_FILEPATH!\" (");
                            writer.WriteLine($"    start \"\" \"!TARGET_FILEPATH!\" !RUN_ARGUMENTS!");
                            writer.WriteLine($"  ) else (");
                            writer.WriteLine($"    echo - File not found: \"!TARGET_FILEPATH!\", not executing!");
                            writer.WriteLine($"  )");
                            writer.WriteLine($") else (");
                            writer.WriteLine($"  echo - Skip execution of application (RUN_AFTER_UPGRADE is not true)");
                            writer.WriteLine($")");
                            writer.WriteLine();


                            WriteWindowsScriptEnd(writer);
                        }

                        CompleteWindowsScript(upgradeScriptFilePath);
                        cancellationToken.ThrowIfCancellationRequested();
                        await RaiseInstallUpdateCompletedAsync(downloadedAsset, forceTerminate, cancellationToken).ConfigureAwait(false);

                        var startInfo = ProcessHelper.CreateShellScriptProcessStartInfo(upgradeScriptFilePath);
                        startInfo.WorkingDirectory = tmpPath;
                        var result = StartUpdateHelperProcess(startInfo);

                        if (result != 0)
                        {
                            return false;
                        }

                        cleanupTransferredToScript = true;


                        if (forceTerminate)
                        {
                            Environment.Exit(0); // Exit the application to install
                        }

                        return true;
                    }
                    else
                    {
                        string upgradeScriptFilePath;
                        using (var writer = CreateScriptFile(out upgradeScriptFilePath))
                        {
                            WriteLinuxScriptHeader(writer);
                            writer.WriteLine($"SOURCE_FILEPATH={filePath.QuoteBashAnsiCString()}");
                            writer.WriteLine($"CURRENT_FILEPATH={currentFilePath.QuoteBashAnsiCString()}");
                            writer.WriteLine($"TARGET_FILEPATH={targetFilePath.QuoteBashAnsiCString()}");
                            writer.WriteLine($"STAGED_FILEPATH={stagedFilePath.QuoteBashAnsiCString()}");
                            writer.WriteLine($"BACKUP_FILEPATH={backupFilePath.QuoteBashAnsiCString()}");
                            writer.WriteLine();

                            // Source path verification
                            writer.WriteLine("if [ ! -f \"$SOURCE_FILEPATH\" ]; then");
                            writer.WriteLine("  echo \"- Error: Source filepath does not exist\"");
                            writer.WriteLine("  exit 1");
                            writer.WriteLine("fi");
                            writer.WriteLine();

                            if (forceTerminate)
                            {
                                WriteLinuxScriptKillInstances(writer);
                            }

                            WriteLinuxScriptInjectCustomScript(writer);
                            writer.WriteLine("mkdir -p \"$(dirname \"$TARGET_FILEPATH\")\"");
                            UpdatumInstallScript.WriteUnixFileReplacement(writer);
                            writer.WriteLine();

                            if (OperatingSystem.IsMacOS())
                            {
                                writer.WriteLine("echo \"- Removing com.apple.quarantine flag\"");
                                writer.WriteLine(
                                    "xattr -d com.apple.quarantine \"$TARGET_FILEPATH\" &> /dev/null || true");
                                writer.WriteLine();

                                if (InstallUpdateCodesignMacOSApp)
                                {
                                    writer.WriteLine("echo \"- Force codesign to allow the app to run directly\"");
                                    writer.WriteLine("codesign --force --deep --sign - \"$TARGET_FILEPATH\" || true");
                                    writer.WriteLine();
                                }
                            }

                            // Execute the upgraded application
                            writer.WriteLine("if [[ \"${RUN_AFTER_UPGRADE:-False}\" = \"True\" ]]; then");
                            writer.WriteLine("  if [[ -f \"$TARGET_FILEPATH\" ]]; then");
                            writer.WriteLine("    echo \"- Execute the upgraded application\"");
                            writer.WriteLine($"    nohup \"$TARGET_FILEPATH\" \"${{RUN_ARGUMENTS[@]}}\" >/dev/null 2>&1 &");
                            writer.WriteLine("    sleep 1"); // Let the process start
                            writer.WriteLine("    if ps -p $! >/dev/null; then");
                            writer.WriteLine("      echo \"- Success: Application running (PID: $!)\"");
                            writer.WriteLine("    else");
                            writer.WriteLine("      echo \"- Error: Process failed to start\"");
                            writer.WriteLine("    fi");
                            writer.WriteLine("  else");
                            writer.WriteLine("    echo \"- File not found: $TARGET_FILEPATH, not executing!\"");
                            writer.WriteLine("  fi");
                            writer.WriteLine("else");
                            writer.WriteLine(
                                "  echo \"- Skip execution of application (RUN_AFTER_UPGRADE is not true)\"");
                            writer.WriteLine("fi");
                            writer.WriteLine();

                            WriteLinuxScriptEnd(writer);
                        }

                        cancellationToken.ThrowIfCancellationRequested();
                        await RaiseInstallUpdateCompletedAsync(downloadedAsset, forceTerminate, cancellationToken).ConfigureAwait(false);

                        var startInfo = ProcessHelper.CreateShellScriptProcessStartInfo(upgradeScriptFilePath);
                        startInfo.WorkingDirectory = tmpPath;
                        var result = StartUpdateHelperProcess(startInfo);

                        if (result != 0)
                        {
                            return false;
                        }

                        cleanupTransferredToScript = true;

                        if (forceTerminate)
                        {
                            Environment.Exit(0); // Exit the application to install
                        }

                        return true;
                    }
                }

                // Unable to find a valid file type to install
                return false;
            }
            finally
            {
                if (!cleanupTransferredToScript)
                {
                    if (activeScriptFilePath is not null)
                    {
                        foreach (var dataFilePath in Directory.EnumerateFiles(
                                     Path.GetDirectoryName(activeScriptFilePath)!,
                                     Path.GetFileName(activeScriptFilePath) + ".data-*"))
                        {
                            File.Delete(dataFilePath);
                        }

                        File.Delete(activeScriptFilePath);
                    }
                    DeleteTemporaryWorkspace(installWorkspacePath);
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// <p>Sets <see cref="ReleasesAhead"/> lists to the specified release in order to trigger a forced update.</p>
    /// <p>Use this to test your application, for debug purposes or to force a downgrade.</p>
    /// </summary>
    /// <param name="release">The release to set as an update.</param>
    public void ForceTriggerUpdateFromRelease(Release release)
    {
        ReleasesAhead = [release];
        RaiseEvent(UpdateFound);
    }

    /// <summary>
    /// Clears the <see cref="Releases"/> and <see cref="ReleasesAhead"/> lists.
    /// </summary>
    public void Clear()
    {
        Releases = [];
        ReleasesAhead = [];
    }

    #endregion

    #region Static Methods

    /// <summary>
    /// Sanitizes a directory name with the new version name if it uses one and remove the hash if present.
    /// </summary>
    /// <param name="directory">The directory to sanitize.</param>
    /// <param name="newVersion">The new version to replace in directory if it uses a version in it.</param>
    /// <returns>The sanitized directory name, without full path</returns>
    public static string SanitizeDirectoryNameWithVersion(string directory, string newVersion)
    {
        var fileName = Path.GetFileName(directory);

        // Check and replace if the filePath has a version in name
        return ExtractVersionRegex().Replace(fileName, newVersion);
    }

    /// <summary>
    /// Sanitizes a file name with the new version name if it uses one and remove the hash if present.
    /// </summary>
    /// <param name="filePath">The filePath to sanitize.</param>
    /// <param name="newVersion">The new version to replace in filePath if it uses a version in it.</param>
    /// <returns>The sanitized file name, without full path</returns>
    public static string SanitizeFileNameWithVersion(string filePath, string newVersion)
    {
        var filePathSpan = filePath.AsSpan();
        var fileNameNoExt = Path.GetFileNameWithoutExtension(filePathSpan);
        var fileExtension = Path.GetExtension(filePathSpan);

        // Check if the filePath has a hash at the end and strip it
        // - AppImages renames with hash when integrated
        var index = fileNameNoExt.LastIndexOf('_');
        if (index > 0 && fileNameNoExt.Length - index >= 32)
        {
            fileNameNoExt = fileNameNoExt[..index];
        }

        var fileName = SanitizeDirectoryNameWithVersion(fileNameNoExt.ToString(), newVersion);
        return $"{fileName}{fileExtension}";
    }

    /// <summary>
    /// Sanitizes a file name with the new version name if it uses one and remove the hash if present.
    /// </summary>
    /// <param name="filePath">The filePath to sanitize.</param>
    /// <param name="newVersion">The new version to replace in filePath if it uses a version in it.</param>
    /// <returns>The sanitized file name, without full path</returns>
    public static string SanitizeFileNameWithVersion(string filePath, Version newVersion)
    {
        return SanitizeFileNameWithVersion(filePath, newVersion.ToString());
    }

    #endregion

    #region Property Changed

    /// <summary>
    /// Called when a property changes.
    /// </summary>
    /// <param name="e"></param>
    protected virtual void OnPropertyChanged(PropertyChangedEventArgs e)
    {
    }

    /// <summary>
    /// Raises the property changed event for the specified property.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    /// <param name="field"></param>
    /// <param name="value"></param>
    /// <param name="propertyName"></param>
    /// <returns></returns>
    protected bool RaiseAndSetIfChanged<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        RaisePropertyChanged(propertyName);
        return true;
    }

    /// <summary>
    ///     Notifies listeners that a property value has changed.
    /// </summary>
    /// <param name="propertyName">
    ///     Name of the property used to notify listeners.  This
    ///     value is optional and can be provided automatically when invoked from compilers
    ///     that support <see cref="CallerMemberNameAttribute" />.
    /// </param>
    protected void RaisePropertyChanged([CallerMemberName] string? propertyName = null)
    {
        var e = new PropertyChangedEventArgs(propertyName);

        void Raise()
        {
            OnPropertyChanged(e);
            _propertyChanged?.Invoke(this, e);
        }

        var synchronizationContext = EventSynchronizationContext;
        if (synchronizationContext is not null && synchronizationContext != SynchronizationContext.Current)
        {
            synchronizationContext.Post(_ => Raise(), null);
        }
        else
        {
            Raise();
        }
    }

    internal async Task RaiseInstallUpdateCompletedAsync(
        UpdatumDownloadedAsset asset,
        bool waitForHandlers,
        CancellationToken cancellationToken)
    {
        var handler = InstallUpdateCompleted;
        if (handler is null)
        {
            return;
        }

        if (!waitForHandlers)
        {
            RaiseEvent(handler, asset);
            return;
        }

        var context = EventSynchronizationContext;
        if (context is null || context == SynchronizationContext.Current)
        {
            handler(this, asset);
            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ =>
        {
            try
            {
                handler(this, asset);
                completion.TrySetResult();
            }
            catch (Exception exception)
            {
                completion.TrySetException(exception);
            }
        }, null);
        await completion.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
    }
    /// <summary>
    /// Raises an event on the <see cref="EventSynchronizationContext"/> if set, otherwise on the current thread.
    /// </summary>
    /// <param name="handler">The event handler to invoke.</param>
    private void RaiseEvent(EventHandler? handler)
    {
        if (handler is null)
        {
            return;
        }

        if (EventSynchronizationContext is not null)
        {
            EventSynchronizationContext.Post(_ => handler(this, EventArgs.Empty), null);
        }
        else
        {
            handler(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Raises an event with arguments on the <see cref="EventSynchronizationContext"/> if set, otherwise on the current thread.
    /// </summary>
    /// <typeparam name="T">The type of the event arguments.</typeparam>
    /// <param name="handler">The event handler to invoke.</param>
    /// <param name="args">The event arguments.</param>
    private void RaiseEvent<T>(EventHandler<T>? handler, T args)
    {
        if (handler is null)
        {
            return;
        }

        if (EventSynchronizationContext is not null)
        {
            EventSynchronizationContext.Post(_ => handler(this, args), null);
        }
        else
        {
            handler(this, args);
        }
    }

    #endregion
}

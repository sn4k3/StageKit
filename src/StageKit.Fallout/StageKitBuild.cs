using System.Collections;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Fallout.Common;
using Fallout.Common.IO;
using Fallout.Solutions;

namespace StageKit.Fallout;

/// <summary>
/// Provides the StageKit build pipeline: solution and project discovery, software metadata resolved from
/// MSBuild properties, restore/compile/run/publish targets and platform bundles, plus GitHub installation-script
/// generation.
/// </summary>
public abstract partial class StageKitBuild : FalloutBuild
{
    private static readonly string[] MainProjectPropertyNames =
    [
        "ArtifactsPath", "SolutionName", "ProductName", "AssemblyName", "Company", "CompanyRDNS", "Authors", "Summary",
        "Description", "Version", "Copyright", "PackageLicenseExpression", "RepositoryUrl", "PackageTags",
        "FileAssociations", "ContextMenuOpenWithFileAssociations", "UrlSchemes",
        nameof(BuildRuntimeManifestFileName)
    ];

    private readonly Dictionary<string, IReadOnlyDictionary<string, string?>> _evaluatedProjectProperties =
        new(StringComparer.OrdinalIgnoreCase);

    private bool _loggedProjectEvaluationFallback;

    /// <summary>
    /// The configuration parameter
    /// </summary>
    [Parameter("Build configuration (Debug or Release). Defaults to Release.")]
    public BuildConfiguration Configuration { get; protected set; } = BuildConfiguration.Release;

    /// <summary>
    /// Gets a value indicating whether x64 and arm64 macOS executables are combined into one app bundle.
    /// </summary>
    [Parameter(
        "Create one macOS app bundle containing both x64 and arm64 executables. Requires both macOS RIDs. Defaults to false.")]
    public bool PublishMultiArch { get; protected set; }

    /// <summary>
    /// Gets a value indicating whether raw publish directories are removed after publishing.
    /// </summary>
    [Parameter("Delete raw publish directories after publishing. Defaults to false.")]
    public bool DeletePublishDirectories { get; protected set; }

    /// <summary>
    /// Gets the runtime identifiers to publish.
    /// </summary>
    [Parameter(
        "Runtime identifiers to publish. Defaults to win-x64, win-arm64, osx-x64, osx-arm64, linux-x64, and linux-arm64.")]
    public string[] RIds { get; protected set; } =
    [
        "win-x64", "win-arm64",
        "osx-x64", "osx-arm64",
        "linux-x64", "linux-arm64"
    ];

    /// <summary>
    /// Gets the solution discovered from the build root, preferring <c>.slnx</c> over <c>.sln</c>.
    /// </summary>
    public virtual Solution Solution => field ??= LoadSolution(FindSolutionFile(SolutionSearchDirectory));

    /// <summary>
    /// Gets the directory searched for a solution file.
    /// </summary>
    protected virtual AbsolutePath SolutionSearchDirectory => RootDirectory;

    /// <summary>
    /// Gets the list of invalid project names.
    /// </summary>
    public List<string> ExcludedProjectNameTokens { get; } =
    [
        "test",
        "tests",
        "xunit",
        "unit",
        "unittest",
        "unittests",
        "integration",
        "integrationtests",
        "e2e",
        "functional",
        "acceptance",

        "benchmark",
        "benchmarks",
        "perf",
        "performance",

        "build",
        "tools",
        "tooling",
        "scripts",

        "sample",
        "samples",
        "example",
        "examples",
        "demo",
        "demos",

        "mock",
        "mocks",
        "stub",
        "stubs",
        "fake",
        "fakeapp",
        "fakes",

        "docs",
        "documentation"
    ];

    /// <summary>
    /// Gets the main project of the solution, excluding projects with invalid names, see: <see cref="ExcludedProjectNameTokens"/>
    /// </summary>
    /// <remarks>
    /// The <em>last</em> runnable, non-excluded project in solution order wins, so the result depends on how the
    /// solution file orders its projects. Override this property when the solution holds more than one candidate.
    /// </remarks>
    /// <exception cref="Exception">Thrown when no valid runnable project is found in the solution that is not excluded by name.</exception>
    [field: AllowNull]
    [field: MaybeNull]
    public virtual Project MainProject
    {
        get
        {
            var projects = Solution.AllProjects;
            if (field is null)
            {
                var candidates = projects
                    .Where(p =>
                    {
                        var property = GetProjectProperty(p, "FalloutMainProject");
                        if (string.IsNullOrWhiteSpace(property)) return false;
                        return bool.TryParse(property, out var result) && result;
                    })
                    .ToArray();
                if (candidates.Length == 0)
                {
                    candidates = projects
                        .Where(p => !IsExcludedByName(p) && IsRunnableProject(p))
                        .ToArray();
                    if (candidates.Length == 0)
                    {
                        throw new InvalidOperationException(
                            "No valid runnable project found in the solution that is not excluded by name. Please define MainProject directly.");
                    }
                    else if (candidates.Length == 1)
                    {
                        field = candidates[0];
                    }
                    else
                    {
                        throw new InvalidOperationException(
                            $"Multiple runnable projects found in the solution that are not excluded by name. Please specify only one. Candidates: {string.Join(", ", candidates.Select(p => p.Name))}");
                    }
                }
                else if (candidates.Length == 1)
                {
                    field = candidates[0];
                }
                else if (candidates.Length > 1)
                {
                    throw new InvalidOperationException(
                        $"Multiple runnable projects found in the solution that are marked with 'FalloutMainProject=true'. Please specify only one. Candidates: {string.Join(", ", candidates.Select(p => p.Name))}");
                }
                else
                {
                    throw new InvalidOperationException(
                        "No valid runnable project found in the solution that is marked with 'FalloutMainProject=true'. Please define MainProject directly.");
                }
            }

            return field;
        }
    }

    /// <summary>
    /// Gets the artifacts directory, which is the output directory for build artifacts.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public AbsolutePath ArtifactsDirectory
    {
        get
        {
            field ??= GetMainProjectProperty("ArtifactsPath");
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the publish directory, which is the output directory for published artifacts.
    /// </summary>
    public virtual AbsolutePath PublishDirectory => ArtifactsDirectory / "publish";

    /// <summary>
    /// Gets the directory holding the packaging media (application icons) used by the bundle creators.
    /// </summary>
    public virtual AbsolutePath MediaDirectory => RootDirectory / "media";

    /// <summary>
    /// Gets the changelog file path, which is the path to the changelog file in the root directory.
    /// </summary>
    public virtual AbsolutePath ChangelogFile => RootDirectory / "CHANGELOG.md";

    /// <summary>
    /// Gets the release notes file path, which is the path to the release notes file in the root directory.
    /// </summary>
    public virtual AbsolutePath ReleaseNotesFile => RootDirectory / "RELEASE_NOTES.md";

    /// <summary>
    /// Gets the solution name, which is retrieved from the main project's properties or the solution's name.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string SolutionName
    {
        get
        {
            if (field is null)
            {
                field = Solution.Name
                        ?? GetMainProjectProperty("Product")
                        ?? GetMainProjectProperty("AssemblyName")
                        ?? GetMainProjectProperty("SolutionName");
                ThrowIfMissingProperty(field);
            }

            return field;
        }
    }

    /// <summary>
    /// Gets the software name, which is retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public virtual string SoftwareName
    {
        get
        {
            field ??= GetMainProjectProperty("SoftwareName")
                      ?? GetMainProjectProperty("ProductName")
                      ?? GetMainProjectProperty("RepositoryName")
                      ?? GetMainProjectProperty("Product")
                      ?? GetMainProjectProperty("AssemblyName")
                      ?? GetMainProjectProperty("SolutionName")
                      ?? Solution.Name;

            if (string.IsNullOrEmpty(field))
            {
                field = MainProject.Name
                    .Split(['.', '-'], StringSplitOptions.RemoveEmptyEntries)
                    .FirstOrDefault();
            }

            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software company name, which is retrieved from the main project's properties.
    /// </summary>
    /// <example>MyCompany</example>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareCompany
    {
        get
        {
            field ??= GetMainProjectProperty("Company")!;
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software company RDNS, which is retrieved from the main project's properties.
    /// </summary>
    /// <example>com.example</example>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareCompanyRdns
    {
        get
        {
            field ??= GetMainProjectProperty("CompanyRDNS")!;
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software RDNS, which is a combination of the company RDNS and software name.
    /// </summary>
    /// <example>com.example.MySoftware</example>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareRDNS => field ??= $"{SoftwareCompanyRdns}.{SoftwareName}";

    /// <summary>
    /// Gets the software authors, which is retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareAuthors
    {
        get
        {
            field ??= GetMainProjectProperty("Authors")!;
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software package maintainers in RFC 822 format, which is retrieved from the main project's properties.
    /// If the maintainers are not specified, it defaults to the software authors with a no reply email.
    /// </summary>
    public virtual string SoftwarePackageMaintainersRFC822 => field ??= $"{SoftwareAuthors} <noreply@void.com>";

    /// <summary>
    /// Gets the software summary, which is retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareSummary
    {
        get
        {
            var summary = field ?? GetMainProjectProperty("Summary");
            field = string.IsNullOrWhiteSpace(summary) ? SoftwareDescription : summary;

            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software description, which is retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareDescription
    {
        get
        {
            field ??= GetMainProjectProperty("Description")!;
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software version, which is retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public virtual string SoftwareVersion
    {
        get
        {
            if (field is null)
            {
                var version = GetMainProjectProperty("Version");
                if (version is not null && version.EndsWith("-dev", StringComparison.Ordinal))
                    version = version[..^4];

                field = version!;
            }

            ThrowIfMissingProperty(field);

            return field;
        }
    }

    /// <summary>
    /// Gets the software copyright information, which is retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareCopyright
    {
        get
        {
            field ??= GetMainProjectProperty("Copyright")!;
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software license information, which is retrieved from the main project's properties.
    /// </summary>
    /// <example>MIT</example>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareLicense
    {
        get
        {
            field ??= GetMainProjectProperty("PackageLicenseExpression")!;
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software repository URL, which is retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareRepositoryUrl
    {
        get
        {
            field ??= GetMainProjectProperty("RepositoryUrl")!;
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software package tags, which are retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwarePackageTags
    {
        get
        {
            field ??= GetMainProjectProperty("PackageTags")!;
            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the software package tags as a list of individual tags.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string[] SoftwarePackageTagsList =>
        field ??= SoftwarePackageTags.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries)
            .Select(tag => tag.Trim())
            .Where(tag => !string.IsNullOrWhiteSpace(tag))
            .ToArray();

    /// <summary>
    /// Gets the software keywords formatted as a comma-separated list, which is retrieved from the main project's package tags.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public string SoftwareKeywords =>
        field ??= string.Join(", ", SoftwarePackageTagsList);

    /// <summary>
    /// Gets the file-name stem of the executable published by the main project.
    /// </summary>
    /// <remarks>
    /// The value is resolved from the main project's evaluated <c>AssemblyName</c> property and falls back to
    /// the project name when that property is unavailable.
    /// </remarks>
    [field: AllowNull]
    [field: MaybeNull]
    public virtual string SoftwareExecutableFileNameWithoutExtension
    {
        get
        {
            field ??= GetMainProjectProperty("AssemblyName")!;
            if (string.IsNullOrWhiteSpace(field))
                field = MainProject.Name ?? string.Empty;

            ThrowIfMissingProperty(field);
            return field;
        }
    }

    /// <summary>
    /// Gets the build runtime manifest file name, which is retrieved from the main project's properties.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public virtual string BuildRuntimeManifestFileName
    {
        get
        {
            if (string.IsNullOrWhiteSpace(field))
            {
                var fileName = GetMainProjectProperty(nameof(BuildRuntimeManifestFileName));
                if (!string.IsNullOrWhiteSpace(fileName))
                    field = fileName;
            }

            return field ??= "build-runtime.json";
        }
    }

    /// <summary>
    /// Gets the root directory used for temporary publish staging payloads.
    /// </summary>
    protected virtual AbsolutePath PublishStagingDirectory => TemporaryDirectory / "publish-staging";

    /// <summary>
    /// Gets the Unix file permissions to apply to files in each runtime's published output directory.
    /// </summary>
    /// <remarks>
    /// Each key is a nonblank relative path beneath the runtime's publish directory and each value is a mode accepted
    /// by Unix <c>chmod</c>, such as <c>755</c> or <c>u+x</c>. Entries are applied after publishing on Unix-like
    /// runtime identifiers and are ignored for Windows runtimes. Permission changes are a no-op on Windows hosts.
    /// </remarks>
    public Dictionary<string, string> UnixFilePermissions { get; } = [];

    /// <summary>
    /// Gets or sets the options used to create macOS application bundles.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public MacAppBundleOptions MacAppBundleOptions
    {
        get => field ??= CreateMacAppBundleOptions();
        set;
    }

    /// <summary>
    /// Gets or sets the options used to create Linux application bundles.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public LinuxAppBundleOptions LinuxAppBundleOptions
    {
        get => field ??= CreateLinuxAppBundleOptions();
        set;
    }

    /// <summary>
    /// Gets or sets the options used to create Windows installers.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public WindowsInstallerOptions WindowsInstallerOptions
    {
        get => field ??= CreateWindowsInstallerOptions();
        set;
    }

    /// <summary>
    /// Gets or sets the file associations configured across packaging platforms.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public HashSet<FileAssociation> FileAssociations
    {
        get => field ??= CreateFileAssociations();
        set;
    }

    /// <summary>
    /// Gets or sets the custom URL schemes (e.g. 'myapp') configured across packaging platforms.
    /// </summary>
    [field: AllowNull]
    [field: MaybeNull]
    public HashSet<string> UrlSchemes
    {
        get => field ??= CreateUrlSchemes();
        set;
    }

    /// <summary>
    /// Gets the list of targets that this build depends on. These targets will be executed before the current build target.
    /// </summary>
    protected Target[] DependOnTargets { get; set; } = [];

    /// <summary>
    /// Creates the default macOS application bundle options.
    /// </summary>
    /// <remarks>
    /// Resolved lazily on first use so derived builds can customize the options without forcing MSBuild
    /// project evaluation from their constructor.
    /// </remarks>
    /// <returns>The default macOS application bundle options.</returns>
    protected virtual MacAppBundleOptions CreateMacAppBundleOptions()
    {
        return new MacAppBundleOptions(this);
    }

    /// <summary>
    /// Creates the default Linux application bundle options.
    /// </summary>
    /// <remarks>
    /// Resolved lazily on first use so derived builds can customize the options without forcing MSBuild
    /// project evaluation from their constructor.
    /// </remarks>
    /// <returns>The default Linux application bundle options.</returns>
    protected virtual LinuxAppBundleOptions CreateLinuxAppBundleOptions()
    {
        return new LinuxAppBundleOptions(this);
    }

    /// <summary>
    /// Creates the default Windows installer options.
    /// </summary>
    /// <remarks>
    /// Resolved lazily on first use so derived builds can customize the options without forcing MSBuild
    /// project evaluation from their constructor.
    /// </remarks>
    /// <returns>The default Windows installer options.</returns>
    protected virtual WindowsInstallerOptions CreateWindowsInstallerOptions()
    {
        return new WindowsInstallerOptions(this);
    }

    /// <summary>
    /// Creates the default file associations.
    /// </summary>
    /// <returns>The default file associations.</returns>
    protected virtual HashSet<FileAssociation> CreateFileAssociations()
    {
        var associations = new HashSet<FileAssociation>();
        var contextMenuSetting = GetMainProjectProperty("FileAssociations");
        if (string.IsNullOrWhiteSpace(contextMenuSetting))
        {
            contextMenuSetting = GetMainProjectProperty("ContextMenuOpenWithFileAssociations");
        }

        if (!string.IsNullOrWhiteSpace(contextMenuSetting))
        {
            var tokens = contextMenuSetting.Split([';', ','], StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                var trimmed = token.Trim();
                if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    associations.Add(new FileAssociation(trimmed));
                }
            }
        }

        return associations;
    }

    /// <summary>
    /// Creates the default URL schemes.
    /// </summary>
    /// <returns>The default URL schemes.</returns>
    protected virtual HashSet<string> CreateUrlSchemes()
    {
        var schemes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var schemeSetting = GetMainProjectProperty("UrlSchemes");
        if (!string.IsNullOrWhiteSpace(schemeSetting))
        {
            var tokens = schemeSetting.Split([';', ','], StringSplitOptions.RemoveEmptyEntries);
            foreach (var token in tokens)
            {
                var trimmed = token.Trim().TrimEnd(':', '/');
                if (!string.IsNullOrWhiteSpace(trimmed))
                {
                    schemes.Add(trimmed);
                }
            }
        }

        return schemes;
    }


    /// <summary>
    /// Gets the public build variables written by the <see cref="Print"/> target.
    /// </summary>
    /// <returns>A name/value map ordered by variable name.</returns>
    protected virtual IReadOnlyDictionary<string, string> GetPrintVariables()
    {
        var variables = new SortedDictionary<string, string>(StringComparer.Ordinal);
        AddPrintVariable(variables, nameof(RootDirectory), () => RootDirectory);
        AddPrintVariable(variables, nameof(TemporaryDirectory), () => TemporaryDirectory);
        AddPrintVariable(variables, nameof(BuildAssemblyDirectory), () => BuildAssemblyDirectory);
        AddPrintVariable(variables, nameof(BuildAssemblyFile), () => BuildAssemblyFile);
        AddPrintVariable(variables, nameof(BuildProjectDirectory), () => BuildProjectDirectory);
        AddPrintVariable(variables, nameof(BuildProjectFile), () => BuildProjectFile);
        AddPrintVariable(variables, "SolutionDirectory", () => Solution.Directory);

        var properties = GetType()
            .GetProperties(BindingFlags.Instance | BindingFlags.Public)
            .Where(property => property.CanRead &&
                               property.GetIndexParameters().Length == 0 &&
                               property.DeclaringType is not null &&
                               typeof(StageKitBuild).IsAssignableFrom(property.DeclaringType) &&
                               !typeof(Target).IsAssignableFrom(property.PropertyType));

        foreach (var property in properties)
        {
            try
            {
                var value = property.GetValue(this);
                variables[property.Name] = property.Name == nameof(MacPassword) && value is string { Length: > 0 }
                    ? "***"
                    : FormatPrintValue(value);
            }
            catch (Exception exception)
            {
                var failure = (exception as TargetInvocationException)?.InnerException ?? exception;
                variables[property.Name] = $"<error: {failure.Message}>";
            }
        }

        variables["IsLinux"] = EnvironmentInfo.IsLinux.ToString();
        variables["IsOsx"] = EnvironmentInfo.IsOsx.ToString();
        variables["IsWin"] = EnvironmentInfo.IsWin.ToString();
        variables["IsWsl"] = EnvironmentInfo.IsWsl.ToString();

        return variables;
    }

    private static void AddPrintVariable(IDictionary<string, string> variables, string name,
        Func<object?> getValue)
    {
        try
        {
            variables[name] = FormatPrintValue(getValue());
        }
        catch (Exception exception)
        {
            variables[name] = $"<error: {exception.Message}>";
        }
    }

    private static readonly JsonSerializerOptions PrintJsonOptions = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver
        {
            Modifiers =
            {
                static typeInfo =>
                {
                    if (!typeof(global::StageKit.Fallout.MacAppBundleOptions).IsAssignableFrom(typeInfo.Type))
                        return;

                    var password = typeInfo.Properties.First(p => p.Name == nameof(MacAppBundleOptions.Password));
                    var getPassword = password.Get;
                    password.Get = value =>
                    {
                        var secret = getPassword?.Invoke(value);
                        return secret is string { Length: > 0 } ? "***" : secret;
                    };
                }
            }
        }
    };

    private static string FormatPrintValue(object? value)
    {
        if (value is null)
            return "<null>";

        if (value is string text)
            return text;

        if (value is global::StageKit.Fallout.MacAppBundleOptions or
            global::StageKit.Fallout.LinuxAppBundleOptions or
            global::StageKit.Fallout.WindowsInstallerOptions or
            FileAssociation)
            return JsonSerializer.Serialize(value, value.GetType(), PrintJsonOptions);

        if (value is Solution solution)
            return solution.Path.ToString();

        if (value is Delegate callback)
            return $"{callback.Method.DeclaringType?.FullName}.{callback.Method.Name}";

        if (value is IEnumerable collection)
            return $"[{string.Join(", ", collection.Cast<object?>().Select(FormatPrintValue))}]";

        return value.ToString() ?? string.Empty;
    }
}
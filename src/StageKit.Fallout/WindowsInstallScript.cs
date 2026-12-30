using StageKit.Primitives;
using StageKit.Runtime;

namespace StageKit.Fallout;

/// <summary>
/// Creates the Windows GitHub Releases installation script emitted by
/// <see cref="StageKitBuild.GenerateInstallScript"/>.
/// </summary>
internal static class WindowsInstallScript
{
    private static readonly IReadOnlyDictionary<ApplicationPackagingType, string> PackageTypeNames =
        new Dictionary<ApplicationPackagingType, string>
        {
            [ApplicationPackagingType.WindowsInstaller] = "windows-installer",
            [ApplicationPackagingType.DotNetSingleFile] = "dotnet-single-file",
            [ApplicationPackagingType.Portable] = "portable"
        };

    internal static bool SupportsAny(IEnumerable<ApplicationPackagingType> packagingTypes)
    {
        ArgumentNullException.ThrowIfNull(packagingTypes);
        return packagingTypes.Any(PackageTypeNames.ContainsKey);
    }

    internal static string Create(
        string repositoryUrl,
        string applicationName,
        string executableName,
        IReadOnlyCollection<ApplicationPackagingType> selectedPackagingTypes,
        string? wingetPackageId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryUrl);
        ArgumentException.ThrowIfNullOrWhiteSpace(applicationName);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);
        ArgumentNullException.ThrowIfNull(selectedPackagingTypes);

        applicationName = FileUtilities.ValidatePathLeafName(applicationName, nameof(applicationName));
        executableName = FileUtilities.ValidatePathLeafName(executableName, nameof(executableName));
        var repository = InstallScript.GetGitHubRepository(repositoryUrl);
        var selected = selectedPackagingTypes.ToHashSet();
        var packageTypes = ApplicationPackagingInfo.KnownPackagingTypes.Keys
            .Where(selected.Contains)
            .Where(PackageTypeNames.ContainsKey)
            .Select(packagingType => PackageTypeNames[packagingType])
            .ToArray();
        if (packageTypes.Length == 0)
        {
            throw new InvalidOperationException(
                "None of the selected Fallout packaging types can be installed by the generated PowerShell script.");
        }

        var packageTypeLines = string.Join('\n', packageTypes.Select(type => $"    '{type}'"));
        var applicationSlug = LinuxPackage.GetPackageName(applicationName);
        wingetPackageId = string.IsNullOrWhiteSpace(wingetPackageId) ? string.Empty : wingetPackageId.Trim();
        if (wingetPackageId.Contains('\r') || wingetPackageId.Contains('\n'))
            throw new ArgumentException("The WinGet package identifier cannot contain line breaks.",
                nameof(wingetPackageId));

        return Template
            .Replace("{{REPOSITORY}}", EscapeSingleQuoted(repository), StringComparison.Ordinal)
            .Replace("{{APPLICATION_NAME}}", EscapeSingleQuoted(applicationName), StringComparison.Ordinal)
            .Replace("{{APPLICATION_SLUG}}", EscapeSingleQuoted(applicationSlug), StringComparison.Ordinal)
            .Replace("{{EXECUTABLE_NAME}}", EscapeSingleQuoted(string.Concat(executableName, ".exe")),
                StringComparison.Ordinal)
            .Replace("{{SINGLE_FILE_NAME}}", EscapeSingleQuoted(string.Concat(applicationName, ".exe")),
                StringComparison.Ordinal)
            .Replace("{{WINGET_PACKAGE_ID}}", EscapeSingleQuoted(wingetPackageId), StringComparison.Ordinal)
            .Replace("{{PACKAGE_TYPES}}", packageTypeLines, StringComparison.Ordinal)
            .Replace("{{PATH_BROADCAST_FUNCTION}}", PathBroadcastFunction, StringComparison.Ordinal)
            .ReplaceLineEndings("\r\n") + "\r\n";
    }

    private static string EscapeSingleQuoted(string value)
    {
        return value.Replace("'", "''", StringComparison.Ordinal);
    }

    internal const string PathBroadcastFunction = """
        function Send-EnvironmentChange {
            if (-not ('StageKitInstall.NativeMethods' -as [type])) {
                Add-Type -Namespace StageKitInstall -Name NativeMethods -MemberDefinition @'
        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        public static extern System.IntPtr SendMessageTimeout(System.IntPtr window, uint message, System.UIntPtr wParam,
            string lParam, uint flags, uint timeout, out System.UIntPtr result);
        '@ -ErrorAction Stop
            }
            $result = [UIntPtr]::Zero
            [void] [StageKitInstall.NativeMethods]::SendMessageTimeout([IntPtr] 0xffff, 0x001a, [UIntPtr]::Zero,
                'Environment', 2, 1000, [ref] $result)
        }
        """;

    private const string Template = """
                                    [CmdletBinding()]
                                    param(
                                        [Parameter(Position = 0)]
                                        [string] $Command = 'install',

                                        [Parameter(Position = 1)]
                                        [Alias('v')]
                                        [string] $Version = 'latest',

                                        [Alias('h')]
                                        [switch] $Help,

                                        [Alias('l')]
                                        [switch] $List,

                                        [Alias('list-changelog')]
                                        [switch] $ListChangelog,

                                        [ValidateRange(1, 2147483647)]
                                        [int] $ChangelogLimit = 20
                                    )

                                    Set-StrictMode -Version Latest
                                    $ErrorActionPreference = 'Stop'
                                    $Repository = '{{REPOSITORY}}'
                                    $ApplicationName = '{{APPLICATION_NAME}}'
                                    $ApplicationSlug = '{{APPLICATION_SLUG}}'
                                    $ExecutableName = '{{EXECUTABLE_NAME}}'
                                    $SingleFileName = '{{SINGLE_FILE_NAME}}'
                                    $WinGetPackageId = '{{WINGET_PACKAGE_ID}}'
                                    $PackageTypes = @(
                                    {{PACKAGE_TYPES}}
                                    )
                                    $ScriptName = if ([string]::IsNullOrWhiteSpace($MyInvocation.MyCommand.Name)) {
                                        'install.ps1'
                                    } else {
                                        $MyInvocation.MyCommand.Name
                                    }

                                    function Show-Header {
                                        Write-Host ''
                                        Write-Host '============================================================'
                                        Write-Host " $ApplicationName installer"
                                        Write-Host '============================================================'
                                        Write-Host 'Usage:'
                                        Write-Host "  .\$ScriptName [install] [latest|VERSION]"
                                        Write-Host "  .\$ScriptName -Version VERSION"
                                        Write-Host "  .\$ScriptName -List"
                                        Write-Host "  .\$ScriptName -ListChangelog [-ChangelogLimit LIMIT]"
                                        Write-Host "  .\$ScriptName help"
                                        Write-Host 'Commands:'
                                        Write-Host '  install [VERSION]   Install or downgrade to the latest or selected version.'
                                        Write-Host '  list                Show the available published release versions.'
                                        Write-Host '  list-changelog      Show release changelogs (default: 20 versions).'
                                        Write-Host '  help                Show detailed help and examples.'
                                        Write-Host 'Options:'
                                        Write-Host '  -Version VERSION    Pick a release version, including an older version.'
                                        Write-Host '  -List               Show the available published release versions.'
                                        Write-Host '  -ListChangelog      Show release changelogs (default: 20 versions).'
                                        Write-Host '  -ChangelogLimit N   Limit the number of changelog versions.'
                                        Write-Host '  -Help                Show detailed help.'
                                        Write-Host '============================================================'
                                        Write-Host ''
                                    }

                                    function Show-Help {
                                        Show-Header
                                        Write-Host 'The installer selects the best compatible Windows asset published for this system.'
                                        Write-Host 'Selecting an older release installs or downgrades to that version when the package permits it.'
                                        Write-Host ''
                                        Write-Host 'Examples:'
                                        Write-Host "  .\$ScriptName"
                                        Write-Host "  .\$ScriptName install v1.2.3"
                                        Write-Host "  .\$ScriptName -Version 1.2.3"
                                        Write-Host "  .\$ScriptName -List"
                                        Write-Host "  .\$ScriptName -ListChangelog"
                                        Write-Host "  .\$ScriptName -ListChangelog -ChangelogLimit 5"
                                        Write-Host "  .\$ScriptName help"
                                    }

                                    function Stop-Install([string] $Message) {
                                        Write-Host "Error: $Message" -ForegroundColor Red
                                        Write-Host "Run .\$ScriptName help for usage."
                                        exit 1
                                    }

                                    function Install-WithWinGet {
                                        if ([string]::IsNullOrWhiteSpace($WinGetPackageId)) {
                                            return $false
                                        }

                                        $winGetCommand = Get-Command -Name 'winget.exe' -CommandType Application `
                                            -ErrorAction SilentlyContinue
                                        if ($null -eq $winGetCommand) {
                                            Write-Host 'WinGet is unavailable; falling back to the GitHub release asset.'
                                            return $false
                                        }

                                        $winGetArguments = @(
                                            'install'
                                            '--id'
                                            $WinGetPackageId
                                            '--exact'
                                            '--source'
                                            'winget'
                                            '--silent'
                                            '--accept-package-agreements'
                                            '--accept-source-agreements'
                                            '--disable-interactivity'
                                        )
                                        if ($Version -ne 'latest') {
                                            $winGetArguments += @('--version', ($Version -replace '^[vV]', ''), '--force')
                                        }

                                        Write-Host "Installing $ApplicationName with WinGet..."
                                        try {
                                            & $winGetCommand.Source @winGetArguments | Out-Host
                                            $winGetExitCode = $LASTEXITCODE
                                        } catch {
                                            Write-Host "WinGet could not install $ApplicationName. Falling back to the GitHub release asset."
                                            return $false
                                        }

                                        if ($winGetExitCode -eq 0) {
                                            Write-Host "$ApplicationName was installed successfully with WinGet."
                                            return $true
                                        }

                                        Write-Host "WinGet exited with code $winGetExitCode. Falling back to the GitHub release asset."
                                        return $false
                                    }

                                    function Get-Architecture {
                                        $processorArchitecture = if ([string]::IsNullOrWhiteSpace($env:PROCESSOR_ARCHITEW6432)) {
                                            $env:PROCESSOR_ARCHITECTURE
                                        } else {
                                            $env:PROCESSOR_ARCHITEW6432
                                        }

                                        switch ($processorArchitecture) {
                                            { $_ -in 'AMD64', 'x86_64' } { return 'x64' }
                                            { $_ -in 'ARM64', 'AARCH64' } { return 'arm64' }
                                            default { Stop-Install "Unsupported architecture: $processorArchitecture" }
                                        }
                                    }

                                    function Resolve-Arguments {
                                        if ($Help -or $Command -in 'help', '-h', '--help') {
                                            return [pscustomobject]@{
                                                Action = 'help'
                                                Version = 'latest'
                                            }
                                        }

                                        if ($List -or $Command -in 'list', '-l', '--list') {
                                            return [pscustomobject]@{
                                                Action = 'list'
                                                Version = 'latest'
                                            }
                                        }

                                        if ($ListChangelog -or $Command -in 'list-changelog', '--list-changelog') {
                                            return [pscustomobject]@{
                                                Action = 'list-changelog'
                                                Version = 'latest'
                                            }
                                        }

                                        if ($Command -eq 'install') {
                                            return [pscustomobject]@{
                                                Action = 'install'
                                                Version = $Version
                                            }
                                        }

                                        if ($Version -eq 'latest') {
                                            return [pscustomobject]@{
                                                Action = 'install'
                                                Version = $Command
                                            }
                                        }

                                        Stop-Install "Unknown command: $Command"
                                    }

                                    function Test-HttpNotFound($ErrorRecord) {
                                        try {
                                            if ([int]$ErrorRecord.Exception.Response.StatusCode -eq 404) {
                                                return $true
                                            }
                                        } catch {}

                                        try {
                                            return [int]$ErrorRecord.Exception.StatusCode -eq 404
                                        } catch {}

                                        return $false
                                    }

                                    function Show-AvailableVersions {
                                        $headers = @{
                                            Accept = 'application/vnd.github+json'
                                            'X-GitHub-Api-Version' = '2022-11-28'
                                        }
                                        $versions = @()
                                        $page = 1
                                        do {
                                            $releaseUri = "https://api.github.com/repos/$Repository/releases?per_page=100&page=$page"
                                            try {
                                                $releaseResponse = Invoke-RestMethod -Uri $releaseUri -Headers $headers
                                                $releases = @($releaseResponse)
                                            } catch {
                                                Stop-Install "Unable to retrieve available versions from $Repository. $($_.Exception.Message)"
                                            }

                                            $versions += @($releases | ForEach-Object { $_.tag_name } |
                                                Where-Object { -not [string]::IsNullOrWhiteSpace($_) })
                                            $page++
                                        } while ($releases.Count -eq 100)

                                        if ($versions.Count -eq 0) {
                                            Stop-Install "No published release versions were found for $Repository."
                                        }

                                        Write-Host "Available versions for ${ApplicationName}:"
                                        foreach ($availableVersion in $versions) {
                                            Write-Host "  $availableVersion"
                                        }
                                    }

                                    function Show-ReleaseChangelogs([int] $Limit) {
                                        $headers = @{
                                            Accept = 'application/vnd.github+json'
                                            'X-GitHub-Api-Version' = '2022-11-28'
                                        }
                                        $availableReleases = @()
                                        $page = 1
                                        $pageSize = [Math]::Min(100, $Limit)
                                        do {
                                            $releaseUri = "https://api.github.com/repos/$Repository/releases?per_page=$pageSize&page=$page"
                                            try {
                                                $releaseResponse = Invoke-RestMethod -Uri $releaseUri -Headers $headers
                                                $releases = @($releaseResponse)
                                            } catch {
                                                Stop-Install "Unable to retrieve release changelogs from $Repository. $($_.Exception.Message)"
                                            }

                                            $pageReleases = @($releases | Where-Object {
                                                -not [string]::IsNullOrWhiteSpace($_.tag_name)
                                            })
                                            $remaining = $Limit - $availableReleases.Count
                                            $availableReleases += @($pageReleases | Select-Object -First $remaining)
                                            $page++
                                        } while ($releases.Count -eq $pageSize -and $availableReleases.Count -lt $Limit)

                                        if ($availableReleases.Count -eq 0) {
                                            Stop-Install "No published release changelogs were found for $Repository."
                                        }

                                        Write-Host "Published changelog for ${ApplicationName}:"
                                        foreach ($release in $availableReleases) {
                                            $availableVersion = $release.tag_name -replace '^[vV]', ''
                                            Write-Host ''
                                            Write-Host "# $availableVersion"
                                            Write-Host ''
                                            if ([string]::IsNullOrWhiteSpace($release.body)) {
                                                Write-Host 'No changelog provided.'
                                            } else {
                                                Write-Host $release.body
                                            }
                                        }
                                    }

                                    function Get-Release {
                                        $headers = @{
                                            Accept = 'application/vnd.github+json'
                                            'X-GitHub-Api-Version' = '2022-11-28'
                                        }

                                        if ($Version -eq 'latest') {
                                            $releaseUri = "https://api.github.com/repos/$Repository/releases/latest"
                                        } else {
                                            if ($Version -notmatch '^v?[0-9]+(\.[0-9]+){1,3}([-+][0-9A-Za-z.-]+)?$') {
                                                Stop-Install "Invalid version '$Version'. Use latest or a release tag such as v1.2.3."
                                            }

                                            $escapedVersion = [Uri]::EscapeDataString($Version)
                                            $releaseUri = "https://api.github.com/repos/$Repository/releases/tags/$escapedVersion"
                                        }

                                        try {
                                            return Invoke-RestMethod -Uri $releaseUri -Headers $headers
                                        } catch {
                                            $initialError = $_
                                            if ($Version -eq 'latest') {
                                                Stop-Install "Unable to resolve the latest release from $Repository. $($_.Exception.Message)"
                                            }

                                            if (-not $Version.StartsWith('v', [StringComparison]::OrdinalIgnoreCase)) {
                                                $escapedVersion = [Uri]::EscapeDataString("v$Version")
                                                $releaseUri = "https://api.github.com/repos/$Repository/releases/tags/$escapedVersion"
                                                try {
                                                    return Invoke-RestMethod -Uri $releaseUri -Headers $headers
                                                } catch {
                                                    if ((Test-HttpNotFound $initialError) -or (Test-HttpNotFound $_)) {
                                                        Stop-Install "Release version '$Version' was not found in $Repository."
                                                    }

                                                    Stop-Install "Unable to resolve release '$Version' from $Repository. $($_.Exception.Message)"
                                                }
                                            }

                                            if (Test-HttpNotFound $initialError) {
                                                Stop-Install "Release version '$Version' was not found in $Repository."
                                            }

                                            Stop-Install "Unable to resolve release '$Version' from $Repository. $($initialError.Exception.Message)"
                                        }
                                    }

                                    function Find-Asset($Release, [string] $PackageType, [string] $Architecture) {
                                        $runtimeIdentifier = "win-$Architecture"
                                        $extensions = switch ($PackageType) {
                                            'windows-installer' { '.msi', '.exe' }
                                            'dotnet-single-file' { '.exe' }
                                            'portable' { '.zip' }
                                            default { @() }
                                        }

                                        foreach ($extension in $extensions) {
                                            $asset = @($Release.assets) |
                                                Where-Object { $_.name -like "*$runtimeIdentifier*$extension" } |
                                                Select-Object -First 1
                                            if ($null -ne $asset) {
                                                return [pscustomobject]@{
                                                    PackageType = $PackageType
                                                    Asset = $asset
                                                }
                                            }
                                        }

                                        return $null
                                    }

                                    function Select-Asset($Release, [string] $Architecture) {
                                        foreach ($packageType in $PackageTypes) {
                                            $selection = Find-Asset $Release $packageType $Architecture
                                            if ($null -ne $selection) {
                                                return $selection
                                            }
                                        }

                                        Stop-Install "No selected package is available for win-$Architecture."
                                    }

                                    function Test-IsAdministrator {
                                        $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
                                        $principal = [Security.Principal.WindowsPrincipal]::new($identity)
                                        return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
                                    }

                                    function Start-Installer([string] $Path) {
                                        $extension = [IO.Path]::GetExtension($Path)
                                        if ($extension -ieq '.msi') {
                                            $parameters = @{
                                                FilePath = "$env:SystemRoot\System32\msiexec.exe"
                                                ArgumentList = @('/i', "`"$Path`"", '/passive', '/norestart')
                                                Wait = $true
                                                PassThru = $true
                                            }
                                        } else {
                                            $parameters = @{
                                                FilePath = $Path
                                                Wait = $true
                                                PassThru = $true
                                            }
                                        }

                                        if (-not (Test-IsAdministrator)) {
                                            $parameters.Verb = 'RunAs'
                                        }

                                        $process = Start-Process @parameters
                                        if ($process.ExitCode -notin 0, 1641, 3010) {
                                            Stop-Install "The Windows installer exited with code $($process.ExitCode)."
                                        }
                                    }

                                    {{PATH_BROADCAST_FUNCTION}}

                                    function Test-PathEntry([string] $Entry, [string] $Directory) {
                                        $expanded = [Environment]::ExpandEnvironmentVariables($Entry.Trim().Trim('"'))
                                        return [string]::Equals($expanded.TrimEnd('\', '/'), $Directory.TrimEnd('\', '/'),
                                            [StringComparison]::OrdinalIgnoreCase)
                                    }

                                    function Add-ToUserPath([string] $Directory) {
                                        $key = [Microsoft.Win32.Registry]::CurrentUser.CreateSubKey('Environment')
                                        try {
                                            $userPath = $key.GetValue('Path', $null, [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
                                            $entries = @(([string] $userPath) -split ';')
                                            if (-not ($entries | Where-Object { Test-PathEntry $_ $Directory })) {
                                                $kind = if ($null -eq $userPath) { [Microsoft.Win32.RegistryValueKind]::String } else { $key.GetValueKind('Path') }
                                                $newPath = if ([string]::IsNullOrEmpty($userPath)) { $Directory } else { "$userPath;$Directory" }
                                                $key.SetValue('Path', $newPath, $kind)
                                                Send-EnvironmentChange
                                            }
                                        } finally {
                                            $key.Dispose()
                                        }

                                        if (-not (($env:Path -split ';') | Where-Object { Test-PathEntry $_ $Directory })) {
                                            $env:Path = "$Directory;$env:Path"
                                        }
                                    }

                                    function Assert-NoMsiInstall([string] $Destination) {
                                        $registryPaths = @(
                                            'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
                                            'HKCU:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'
                                            'HKLM:\Software\Microsoft\Windows\CurrentVersion\Uninstall'
                                            'HKLM:\Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall'
                                        )
                                        foreach ($root in $registryPaths) {
                                            if (-not (Test-Path -LiteralPath $root)) { continue }
                                            foreach ($key in Get-ChildItem -LiteralPath $root -ErrorAction SilentlyContinue) {
                                                if ($key.GetValue('WindowsInstaller') -eq 1 -and $key.GetValue('DisplayName') -eq $ApplicationName) {
                                                    $location = [string] $key.GetValue('InstallLocation')
                                                    if ($location -and (Test-PathEntry $location $Destination)) {
                                                        Stop-Install "An MSI installation of $ApplicationName already occupies $Destination. Uninstall it first."
                                                    }
                                                }
                                            }
                                        }
                                    }

                                    function Install-SingleFile([string] $Path) {
                                        $destination = Join-Path $env:LOCALAPPDATA "Programs\$ApplicationSlug"
                                        Assert-NoMsiInstall $destination
                                        New-Item -ItemType Directory -Path $destination -Force | Out-Null
                                        Copy-Item -LiteralPath $Path -Destination (Join-Path $destination $SingleFileName) -Force
                                        Add-ToUserPath $destination
                                    }

                                    function Restore-PortableFiles([string] $Source, [string] $Destination) {
                                        foreach ($entry in Get-ChildItem -LiteralPath $Source -Force -ErrorAction Stop) {
                                            $target = Join-Path $Destination $entry.Name
                                            $existing = if (Test-Path -LiteralPath $target -ErrorAction Stop) {
                                                Get-Item -LiteralPath $target -Force -ErrorAction Stop
                                            }
                                            if ($entry.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                                                throw "Cannot safely copy the link $($entry.FullName)."
                                            }
                                            if ($entry.PSIsContainer) {
                                                if ($null -eq $existing) {
                                                    [void] [IO.Directory]::CreateDirectory($target)
                                                } elseif (-not $existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                                                    throw "Cannot restore the directory $($entry.FullName) at $target."
                                                }
                                                Restore-PortableFiles $entry.FullName $target
                                            } elseif ($null -eq $existing) {
                                                [IO.File]::Copy($entry.FullName, $target)
                                            }
                                        }
                                    }

                                    function Install-Portable([string] $Path) {
                                        $destination = Join-Path $env:LOCALAPPDATA "Programs\$ApplicationSlug"
                                        Assert-NoMsiInstall $destination
                                        $work = "$destination.install.$([Guid]::NewGuid().ToString('N'))"
                                        $stagingDirectory = Join-Path $work 'new'
                                        $backup = Join-Path $work 'previous'
                                        $hasBackup = $false
                                        try {
                                            [void] [IO.Directory]::CreateDirectory($stagingDirectory)
                                            Expand-Archive -LiteralPath $Path -DestinationPath $stagingDirectory -ErrorAction Stop
                                            $executable = Get-ChildItem -LiteralPath $stagingDirectory -Filter $ExecutableName -File -Recurse -ErrorAction Stop |
                                                Select-Object -First 1
                                            if ($null -eq $executable) {
                                                Stop-Install "The archive does not contain $ExecutableName."
                                            }

                                            $relativeExecutable = $executable.FullName.Substring($stagingDirectory.Length + 1)
                                            $existing = if (Test-Path -LiteralPath $destination -ErrorAction Stop) {
                                                Get-Item -LiteralPath $destination -Force -ErrorAction Stop
                                            }
                                            if ($null -ne $existing) {
                                                if (-not $existing.PSIsContainer -or ($existing.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                                                    Stop-Install "Portable destination is not a regular directory: $destination"
                                                }
                                                $hasEntries = Get-ChildItem -LiteralPath $destination -Force -ErrorAction Stop | Select-Object -First 1
                                                if ($null -ne $hasEntries -and -not (Test-Path -LiteralPath (Join-Path $destination $relativeExecutable) -PathType Leaf -ErrorAction Stop)) {
                                                    Stop-Install "Portable destination is not a previous installation of ${ApplicationName}: $destination"
                                                }
                                            }

                                            $running = Get-Process -ErrorAction Stop | Where-Object {
                                                $_.Path -and $_.Path.StartsWith("$destination\", [StringComparison]::OrdinalIgnoreCase)
                                            } | Select-Object -First 1
                                            if ($null -ne $running) {
                                                Stop-Install "Close $($running.ProcessName) (PID $($running.Id)) before installing to $destination."
                                            }

                                            if ($null -ne $existing) {
                                                [IO.Directory]::Move($destination, $backup)
                                                $hasBackup = $true
                                            }
                                            try {
                                                [IO.Directory]::Move($stagingDirectory, $destination)
                                            } catch {
                                                if ($hasBackup) {
                                                    try {
                                                        [IO.Directory]::Move($backup, $destination)
                                                        $hasBackup = $false
                                                    } catch {
                                                        throw "Could not restore the previous installation. It is saved at $backup. $($_.Exception.Message)"
                                                    }
                                                }
                                                throw "Could not replace the installation at $destination. $($_.Exception.Message)"
                                            }

                                            if ($hasBackup) {
                                                try {
                                                    Restore-PortableFiles $backup $destination
                                                } catch {
                                                    throw "Could not restore all existing files. The previous installation is saved at $backup. $($_.Exception.Message)"
                                                }
                                                Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction Stop
                                                $hasBackup = $false
                                            }

                                            Add-ToUserPath ([IO.Path]::GetDirectoryName((Join-Path $destination $relativeExecutable)))
                                        } finally {
                                            if (-not $hasBackup -and (Test-Path -LiteralPath $work -ErrorAction Stop)) {
                                                Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction Stop
                                            }
                                        }
                                    }

                                    $ResolvedArguments = Resolve-Arguments
                                    $Version = $ResolvedArguments.Version
                                    if ($ResolvedArguments.Action -eq 'help') {
                                        Show-Help
                                        return
                                    }

                                    if ($ResolvedArguments.Action -eq 'list') {
                                        Show-AvailableVersions
                                        return
                                    }
                                    if ($ResolvedArguments.Action -eq 'list-changelog') {
                                        Show-ReleaseChangelogs -Limit $ChangelogLimit
                                        return
                                    }

                                    if (Install-WithWinGet) {
                                        return
                                    }

                                    $Architecture = Get-Architecture
                                    $Release = Get-Release
                                    $Selection = Select-Asset $Release $Architecture
                                    $TemporaryDirectory = Join-Path ([IO.Path]::GetTempPath()) "stagekit-$([Guid]::NewGuid().ToString('N'))"
                                    New-Item -ItemType Directory -Path $TemporaryDirectory | Out-Null

                                    try {
                                        $AssetFile = Join-Path $TemporaryDirectory $Selection.Asset.name
                                        Write-Host "Downloading $ApplicationName ($($Selection.PackageType))..."
                                        Invoke-WebRequest -Uri $Selection.Asset.browser_download_url -OutFile $AssetFile -UseBasicParsing

                                        switch ($Selection.PackageType) {
                                            'windows-installer' { Start-Installer $AssetFile }
                                            'dotnet-single-file' { Install-SingleFile $AssetFile }
                                            'portable' { Install-Portable $AssetFile }
                                            default { Stop-Install "Unsupported package type: $($Selection.PackageType)" }
                                        }

                                        Write-Host "$ApplicationName was installed successfully."
                                    } catch {
                                        Stop-Install $_.Exception.Message
                                    } finally {
                                        Remove-Item -LiteralPath $TemporaryDirectory -Recurse -Force -ErrorAction SilentlyContinue
                                    }
                                    """;
}

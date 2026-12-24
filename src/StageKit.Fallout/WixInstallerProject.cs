#region

using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text;

#endregion

namespace StageKit.Fallout;

/// <summary>
/// Creates the files of a WiX installer project scaffolded by <see cref="StageKitBuild.GenerateWindowsWixInstaller"/>.
/// </summary>
internal static class WixInstallerProject
{
    /// <summary>
    /// The width, in pixels, that WiX expects for both the banner and the dialog artwork.
    /// </summary>
    internal const int ImageWidth = 493;

    /// <summary>
    /// The height, in pixels, that WiX expects for the banner artwork.
    /// </summary>
    internal const int BannerImageHeight = 58;

    /// <summary>
    /// The height, in pixels, that WiX expects for the dialog artwork.
    /// </summary>
    internal const int DialogImageHeight = 312;

    /// <summary>
    /// The width, in pixels, of the dialog artwork area reserved for a logo.
    /// </summary>
    private const int DialogArtworkWidth = 164;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    #region Project files

    /// <summary>
    /// Creates the WiX project file.
    /// </summary>
    /// <param name="x64UpgradeCode">The stable upgrade code used for x64 installers.</param>
    /// <param name="arm64UpgradeCode">The stable upgrade code used for arm64 installers.</param>
    /// <returns>The complete <c>.wixproj</c> contents.</returns>
    internal static string CreateProjectFile(Guid x64UpgradeCode, Guid arm64UpgradeCode)
    {
        return ProjectTemplate
            .Replace(
                "{{UPGRADE_CODE_X64}}",
                FormatUpgradeCode(x64UpgradeCode),
                StringComparison.Ordinal
            )
            .Replace(
                "{{UPGRADE_CODE_ARM64}}",
                FormatUpgradeCode(arm64UpgradeCode),
                StringComparison.Ordinal
            );
    }

    /// <summary>
    /// Creates the authoring file that declares the package, its shortcuts, and the wizard.
    /// </summary>
    /// <returns>The complete <c>Package.wxs</c> contents.</returns>
    internal static string CreatePackageFile()
    {
        return PackageTemplate;
    }

    /// <summary>
    /// Creates the English localization file that titles every wizard dialog.
    /// </summary>
    /// <returns>The complete <c>Strings.en-us.wxl</c> contents.</returns>
    internal static string CreateLocalizationFile()
    {
        return LocalizationTemplate;
    }

    /// <summary>
    /// Creates a placeholder license shown by the wizard's license agreement page.
    /// </summary>
    /// <param name="softwareName">The product name.</param>
    /// <param name="company">The company shown in the copyright line.</param>
    /// <param name="copyright">The copyright line. A blank value composes one from the current year.</param>
    /// <returns>The complete <c>License.rtf</c> contents.</returns>
    internal static string CreateLicenseFile(string softwareName, string company, string? copyright)
    {
        var notice = string.IsNullOrWhiteSpace(copyright)
            ? $"Copyright (c) {DateTime.Now.Year.ToString(CultureInfo.InvariantCulture)} {company}"
            : copyright.Trim();

        return LicenseTemplate
            .Replace("{{SOFTWARE_NAME}}", EscapeRtf(softwareName), StringComparison.Ordinal)
            .Replace("{{COPYRIGHT}}", EscapeRtf(notice), StringComparison.Ordinal);
    }

    /// <summary>
    /// Creates the project readme describing the artwork contract and the pipeline properties.
    /// </summary>
    /// <param name="projectName">The generated project name.</param>
    /// <returns>The complete <c>README.md</c> contents.</returns>
    internal static string CreateReadmeFile(string projectName)
    {
        return ReadmeTemplate.Replace("{{PROJECT_NAME}}", projectName, StringComparison.Ordinal);
    }

    #endregion

    #region Placeholder artwork

    /// <summary>
    /// Creates the placeholder banner shown on every wizard page after the welcome page.
    /// </summary>
    /// <returns>A 493 × 58 PNG image.</returns>
    /// <remarks>The logo area sits at the right edge, matching the layout WiX expects.</remarks>
    internal static byte[] CreateBannerImage()
    {
        return CreatePng(ImageWidth, BannerImageHeight, static (x, _) =>
            x >= ImageWidth - BannerImageHeight
                ? Accent
                : Blend(SurfaceLight, SurfaceDark, (double)x / ImageWidth)
        );
    }

    /// <summary>
    /// Creates the placeholder background shown on the welcome and completion pages.
    /// </summary>
    /// <returns>A 493 × 312 PNG image.</returns>
    /// <remarks>The artwork band occupies the leftmost 164 pixels, matching the layout WiX expects.</remarks>
    internal static byte[] CreateDialogImage()
    {
        return CreatePng(ImageWidth, DialogImageHeight, static (x, y) =>
            x < DialogArtworkWidth
                ? Blend(Accent, AccentDark, (double)y / DialogImageHeight)
                : Blend(SurfaceLight, SurfaceDark, (double)y / DialogImageHeight)
        );
    }

    private static readonly (byte R, byte G, byte B) SurfaceLight = (0xF7, 0xF9, 0xFC);
    private static readonly (byte R, byte G, byte B) SurfaceDark = (0xDD, 0xE4, 0xEE);
    private static readonly (byte R, byte G, byte B) Accent = (0x33, 0x41, 0x5C);
    private static readonly (byte R, byte G, byte B) AccentDark = (0x1E, 0x27, 0x38);

    private static (byte R, byte G, byte B) Blend(
        (byte R, byte G, byte B) from,
        (byte R, byte G, byte B) to,
        double amount
    )
    {
        amount = Math.Clamp(amount, 0, 1);
        return (
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount)
        );
    }

    /// <summary>
    /// Encodes an 8-bit truecolor PNG without any external imaging dependency.
    /// </summary>
    /// <param name="width">The image width in pixels.</param>
    /// <param name="height">The image height in pixels.</param>
    /// <param name="shader">The callback that returns the color of one pixel.</param>
    /// <returns>The encoded PNG bytes.</returns>
    private static byte[] CreatePng(
        int width,
        int height,
        Func<int, int, (byte R, byte G, byte B)> shader
    )
    {
        var stride = 1 + width * 3;
        var raw = new byte[height * stride];
        for (var y = 0; y < height; y++)
        {
            var offset = y * stride + 1; // Leave the leading per-scanline filter byte at zero (no filter).
            for (var x = 0; x < width; x++)
            {
                var (r, g, b) = shader(x, y);
                raw[offset++] = r;
                raw[offset++] = g;
                raw[offset++] = b;
            }
        }

        using var deflated = new MemoryStream();
        using (var compressor = new ZLibStream(deflated, CompressionLevel.SmallestSize, true))
        {
            compressor.Write(raw, 0, raw.Length);
        }

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4), height);
        header[8] = 8; // Bit depth.
        header[9] = 2; // Color type: truecolor.

        using var png = new MemoryStream();
        png.Write(PngSignature);
        WriteChunk(png, "IHDR"u8, header);
        WriteChunk(png, "IDAT"u8, deflated.ToArray());
        WriteChunk(png, "IEND"u8, []);
        return png.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, data.Length);
        stream.Write(length);
        stream.Write(type);
        stream.Write(data);

        Span<byte> checksum = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(checksum, ComputeCrc32(type, data));
        stream.Write(checksum);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var value in type)
        {
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        foreach (var value in data)
        {
            crc = Crc32Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
        }

        return crc ^ 0xFFFFFFFFu;
    }

    private static readonly uint[] Crc32Table = CreateCrc32Table();

    private static uint[] CreateCrc32Table()
    {
        var table = new uint[256];
        for (var i = 0u; i < table.Length; i++)
        {
            var value = i;
            for (var bit = 0; bit < 8; bit++)
            {
                value = (value & 1) != 0 ? 0xEDB88320u ^ (value >> 1) : value >> 1;
            }

            table[i] = value;
        }

        return table;
    }

    #endregion

    #region Helpers

    private static string FormatUpgradeCode(Guid upgradeCode)
    {
        return upgradeCode.ToString("D", CultureInfo.InvariantCulture).ToUpperInvariant();
    }

    /// <summary>
    /// Escapes text for an RTF document, including the non-ASCII characters RTF cannot carry literally.
    /// </summary>
    /// <param name="text">The text to escape.</param>
    /// <returns>The RTF-safe text.</returns>
    internal static string EscapeRtf(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var character in text)
        {
            switch (character)
            {
                case '\\':
                case '{':
                case '}':
                    builder.Append('\\').Append(character);
                    break;
                case '\n':
                    builder.Append("\\par\n");
                    break;
                case '\r':
                    break;
                default:
                    if (character < 128)
                    {
                        builder.Append(character);
                    }
                    else
                    {
                        builder
                            .Append("\\u")
                            .Append(((short)character).ToString(CultureInfo.InvariantCulture))
                            .Append('?');
                    }

                    break;
            }
        }

        return builder.ToString();
    }

    #endregion

    #region Templates

    private const string ProjectTemplate = """
        <Project Sdk="WixToolset.Sdk/7.0.1">

            <PropertyGroup>
                <TargetFrameworks></TargetFrameworks>
                <OutputType>Package</OutputType>
                <AcceptEula>wix7</AcceptEula>
                <!-- ICE57 cannot model HKMU and context-resolved shell folders in a dual-purpose package.
                     ICE61 requires an upper version bound, which intentionally conflicts with allowed downgrades.
                     ICE40 warns that REINSTALLMODE is set, which is intentional; see Package.wxs. -->
                <SuppressIces>$(SuppressIces);ICE40;ICE57;ICE61</SuppressIces>
                <!-- Keep the MSI in the output root while resolving English UI strings. -->
                <Cultures>neutral,en-US</Cultures>
                <InstallerPlatform>$(Platform)</InstallerPlatform>
                <!-- perMachineOrUser (default), perUser, or perMachine. -->
                <InstallerScope Condition="'$(InstallerScope)' == ''">perMachineOrUser</InstallerScope>
                <!-- Set InstallerPathRegistration to Register, UserDefaultNo, or UserDefaultYes here or on
                     the command line; leaving it unset disables PATH registration and hides the option. -->
                <InstallerPathRegistrationMode Condition="'$(InstallerPathRegistration)' == 'Register'">Register</InstallerPathRegistrationMode>
                <InstallerPathRegistrationMode Condition="'$(InstallerPathRegistration)' == 'UserDefaultNo'">UserDefaultNo</InstallerPathRegistrationMode>
                <InstallerPathRegistrationMode Condition="'$(InstallerPathRegistration)' == 'UserDefaultYes'">UserDefaultYes</InstallerPathRegistrationMode>
                <!-- Optional file associations to register application capabilities in the Windows registry; blank disables. -->
                <FileAssociations Condition="'$(FileAssociations)' == ''"></FileAssociations>
                <!-- Optional file patterns or extensions for the Windows Explorer context menu; blank disables. -->
                <ContextMenuOpenWithFileAssociations Condition="'$(ContextMenuOpenWithFileAssociations)' == ''"></ContextMenuOpenWithFileAssociations>
                <!-- Optional URL schemes registered for the application; blank disables. -->
                <UrlSchemes Condition="'$(UrlSchemes)' == ''"></UrlSchemes>
                <LaunchApplicationArguments Condition="'$(LaunchApplicationArguments)' == ''"></LaunchApplicationArguments>
                <DefaultStartMenuShortcut Condition="'$(DefaultStartMenuShortcut)' == ''"></DefaultStartMenuShortcut>
                <DefaultDesktopShortcut Condition="'$(DefaultDesktopShortcut)' == ''"></DefaultDesktopShortcut>
                <ContextMenuOpenWithTitle Condition="'$(ContextMenuOpenWithTitle)' == ''"></ContextMenuOpenWithTitle>
                <ContextMenuOpenWithCommandArgs Condition="'$(ContextMenuOpenWithCommandArgs)' == ''"></ContextMenuOpenWithCommandArgs>
                <OutputName>$(ApplicationName)_$(RuntimeIdentifier)_v$(BuildVersion)</OutputName>
                <LicenseFile>$(MSBuildProjectDirectory)\Resources\License.rtf</LicenseFile>
                <InstallerDialogImage>$(MSBuildProjectDirectory)\Resources\InstallerDialogImage.png</InstallerDialogImage>
                <InstallerBannerImage>$(MSBuildProjectDirectory)\Resources\InstallerBannerImage.png</InstallerBannerImage>
                <AuthenticodeTimestampUrl Condition="'$(AuthenticodeTimestampUrl)' == ''">http://timestamp.digicert.com</AuthenticodeTimestampUrl>
                <SignToolPath Condition="'$(SignToolPath)' == ''">signtool.exe</SignToolPath>
                <SignOutput Condition="'$(AuthenticodeCertificateThumbprint)' != ''">true</SignOutput>
            </PropertyGroup>

            <ItemGroup>
                <BindPath Include="$(PublishDirectory)" BindName="Publish"/>
                <PackageReference Include="WixToolset.UI.wixext" Version="7.0.1"/>
                <PackageReference Include="WixToolset.Util.wixext" Version="7.0.1"/>
            </ItemGroup>

            <PropertyGroup Condition="'$(ArtifactsPath)' != ''">
                <OutputPath>$(ArtifactsPath)\bin\$(MSBuildProjectName)\$(Configuration)\</OutputPath>
                <IntermediateOutputPath>$(ArtifactsPath)\obj\$(MSBuildProjectName)\$(Configuration)\$(OutputName)\</IntermediateOutputPath>
            </PropertyGroup>

            <!-- Generated once; keep these stable so upgrades replace earlier installations. -->
            <PropertyGroup Condition="'$(Platform)' == 'x64'">
                <UpgradeCode>{{UPGRADE_CODE_X64}}</UpgradeCode>
            </PropertyGroup>

            <PropertyGroup Condition="'$(Platform)' == 'arm64'">
                <UpgradeCode>{{UPGRADE_CODE_ARM64}}</UpgradeCode>
            </PropertyGroup>

            <PropertyGroup>
                <Description Condition="'$(Description)' == ''">$(PackageDescription)</Description>
                <Keywords Condition="'$(Keywords)' == '' And '$(PackageTags)' != ''">$([System.String]::Copy('$(PackageTags)').Replace(';', ', '))</Keywords>
                <Keywords Condition="'$(Keywords)' == ''">$(PackageTags)</Keywords>
            </PropertyGroup>

            <PropertyGroup>
                <DefineConstants>$(DefineConstants);ApplicationName=$(ApplicationName);ApplicationExecutableName=$(ApplicationExecutableName);BuildVersion=$(BuildVersion);Company=$(Company);Copyright=$(Copyright);Description=$(Description);Keywords=$(Keywords);PackageTags=$(PackageTags);RepositoryUrl=$(RepositoryUrl);ApplicationIcon=$(ApplicationIcon);LicenseFile=$(LicenseFile);UpgradeCode=$(UpgradeCode);InstallerScope=$(InstallerScope)</DefineConstants>
            </PropertyGroup>

            <PropertyGroup Condition="'$(InstallerPathRegistrationMode)' != ''">
                <DefineConstants>$(DefineConstants);InstallerPathRegistration=$(InstallerPathRegistrationMode)</DefineConstants>
            </PropertyGroup>

            <!-- Optional artwork; omit either property to retain that WixUI default image. -->
            <PropertyGroup Condition="'$(InstallerDialogImage)' != ''">
                <DefineConstants>$(DefineConstants);InstallerDialogImage=$(InstallerDialogImage)</DefineConstants>
            </PropertyGroup>
            <PropertyGroup Condition="'$(InstallerBannerImage)' != ''">
                <DefineConstants>$(DefineConstants);InstallerBannerImage=$(InstallerBannerImage)</DefineConstants>
            </PropertyGroup>

            <ItemGroup>
                <Content Include="Resources\InstallerBannerImage.png"/>
                <Content Include="Resources\InstallerDialogImage.png"/>
                <Content Include="Resources\License.rtf"/>
            </ItemGroup>

            <Target Name="ConfigureFileAssociations" BeforeTargets="BeforeBuild;CoreCompile" Condition="'$(FileAssociations)' != ''">
                <PropertyGroup>
                    <_RawFileAssoc>$([System.String]::Copy('$(FileAssociations)').Replace(',', ';').Replace('%2C', ';').Replace('%3B', ';').Replace('*', ''))</_RawFileAssoc>
                </PropertyGroup>
                <ItemGroup>
                    <_FileAssocSplitItems Include="$(_RawFileAssoc.Split(';', System.StringSplitOptions.RemoveEmptyEntries))" />
                    <_FileAssocTrimmedItems Include="@(_FileAssocSplitItems->Trim())" Condition="'%(Identity)' != ''" />
                    <_FileAssocDotted Include="@(_FileAssocTrimmedItems)" Condition="$([System.String]::Copy('%(Identity)').StartsWith('.')) and '%(Identity)' != '.'" />
                    <_FileAssocDotted Include="@(_FileAssocTrimmedItems->'.%(Identity)')" Condition="!$([System.String]::Copy('%(Identity)').StartsWith('.')) and '%(Identity)' != ''" />
                </ItemGroup>
                <PropertyGroup>
                    <_CleanedFileAssociations Condition="'@(_FileAssocDotted)' != ''">@(_FileAssocDotted, '%3B')</_CleanedFileAssociations>
                    <DefineConstants Condition="'$(_CleanedFileAssociations)' != ''">$(DefineConstants);FileAssociations=$(_CleanedFileAssociations)</DefineConstants>
                </PropertyGroup>
            </Target>

            <Target Name="ConfigureContextMenuOpenWith" BeforeTargets="BeforeBuild;CoreCompile" Condition="'$(ContextMenuOpenWithFileAssociations)' != ''">
                <PropertyGroup>
                    <_RawContextMenuFiles>$([System.String]::Copy('$(ContextMenuOpenWithFileAssociations)').Replace(',', ';').Replace('%2C', ';').Replace('%3B', ';'))</_RawContextMenuFiles>
                </PropertyGroup>
                <ItemGroup>
                    <_ContextMenuSplitItems Include="$(_RawContextMenuFiles.Split(';', System.StringSplitOptions.RemoveEmptyEntries))" />
                    <_ContextMenuTrimmedItems Include="@(_ContextMenuSplitItems->Trim())" Condition="'%(Identity)' != ''" />
                    <_ContextMenuPatterns Include="@(_ContextMenuTrimmedItems)" Condition="$([System.String]::Copy('%(Identity)').StartsWith('*.'))" />
                    <_ContextMenuPatterns Include="@(_ContextMenuTrimmedItems->'*%(Identity)')" Condition="!$([System.String]::Copy('%(Identity)').StartsWith('*.')) and $([System.String]::Copy('%(Identity)').StartsWith('.'))" />
                    <_ContextMenuPatterns Include="@(_ContextMenuTrimmedItems->'*.%(Identity)')" Condition="!$([System.String]::Copy('%(Identity)').StartsWith('*.')) and !$([System.String]::Copy('%(Identity)').StartsWith('.')) and !$([System.String]::Copy('%(Identity)').StartsWith('*'))" />
                    <_ContextMenuPatterns Include="@(_ContextMenuTrimmedItems)" Condition="!$([System.String]::Copy('%(Identity)').StartsWith('*.')) and !$([System.String]::Copy('%(Identity)').StartsWith('.')) and $([System.String]::Copy('%(Identity)').StartsWith('*'))" />
                </ItemGroup>
                <PropertyGroup>
                    <ContextMenuOpenWithAppliesTo Condition="'@(_ContextMenuPatterns)' != ''">@(_ContextMenuPatterns->'System.FileName:&quot;%(Identity)&quot;', ' OR ')</ContextMenuOpenWithAppliesTo>
                    <ContextMenuOpenWithAppliesTo Condition="$([System.String]::Copy('$(ContextMenuOpenWithFileAssociations)').Contains('System.FileName:'))">$(ContextMenuOpenWithFileAssociations)</ContextMenuOpenWithAppliesTo>
                    <DefineConstants>$(DefineConstants);ContextMenuOpenWith=true</DefineConstants>
                    <DefineConstants Condition="'$(ContextMenuOpenWithFileAssociations)' != '*' and '$(ContextMenuOpenWithAppliesTo)' != ''">$(DefineConstants);ContextMenuOpenWithAppliesTo=$(ContextMenuOpenWithAppliesTo)</DefineConstants>
                    <DefineConstants Condition="'$(ContextMenuOpenWithTitle)' != ''">$(DefineConstants);ContextMenuOpenWithTitle=$(ContextMenuOpenWithTitle)</DefineConstants>
                    <DefineConstants Condition="'$(ContextMenuOpenWithCommandArgs)' != ''">$(DefineConstants);ContextMenuOpenWithCommandArgs=$(ContextMenuOpenWithCommandArgs)</DefineConstants>
                </PropertyGroup>
            </Target>

            <Target Name="ConfigureUrlSchemes" BeforeTargets="BeforeBuild;CoreCompile" Condition="'$(UrlSchemes)' != ''">
                <PropertyGroup>
                    <_RawUrlSchemes>$([System.String]::Copy('$(UrlSchemes)').Replace(',', ';').Replace('%2C', ';').Replace('%3B', ';'))</_RawUrlSchemes>
                </PropertyGroup>
                <ItemGroup>
                    <_UrlSchemeSplitItems Include="$(_RawUrlSchemes.Split(';', System.StringSplitOptions.RemoveEmptyEntries))" />
                    <_UrlSchemeTrimmedItems Include="@(_UrlSchemeSplitItems->Trim())" Condition="'%(Identity)' != ''" />
                </ItemGroup>
                <PropertyGroup>
                    <_CleanedUrlSchemes Condition="'@(_UrlSchemeTrimmedItems)' != ''">@(_UrlSchemeTrimmedItems, '%3B')</_CleanedUrlSchemes>
                    <DefineConstants Condition="'$(_CleanedUrlSchemes)' != ''">$(DefineConstants);UrlSchemes=$(_CleanedUrlSchemes)</DefineConstants>
                </PropertyGroup>
            </Target>

            <Target Name="ConfigureInstallerCustomizations" BeforeTargets="BeforeBuild;CoreCompile">
                <PropertyGroup>
                    <DefineConstants Condition="'$(LaunchApplicationArguments)' != ''">$(DefineConstants);LaunchApplicationArguments=$(LaunchApplicationArguments)</DefineConstants>
                    <DefineConstants Condition="'$(DefaultStartMenuShortcut)' != ''">$(DefineConstants);DefaultStartMenuShortcut=$(DefaultStartMenuShortcut)</DefineConstants>
                    <DefineConstants Condition="'$(DefaultDesktopShortcut)' != ''">$(DefineConstants);DefaultDesktopShortcut=$(DefaultDesktopShortcut)</DefineConstants>
                </PropertyGroup>
            </Target>

            <Target Name="ValidateInstallerInputs" BeforeTargets="CoreCompile">
                <Error Condition="'$(InstallerDialogImage)' != '' And !Exists('$(InstallerDialogImage)')"
                       Text="Installer dialog image '$(InstallerDialogImage)' does not exist."/>
                <Error Condition="'$(InstallerBannerImage)' != '' And !Exists('$(InstallerBannerImage)')"
                       Text="Installer banner image '$(InstallerBannerImage)' does not exist."/>
                <Error Condition="'$(PublishDirectory)' == ''"
                       Text="PublishDirectory must be provided by the Fallout publish pipeline."/>
                <Error Condition="'$(ApplicationName)' == ''"
                       Text="ApplicationName must be provided by the Fallout publish pipeline."/>
                <Error Condition="'$(ApplicationExecutableName)' == ''"
                       Text="ApplicationExecutableName must be provided by the Fallout publish pipeline."/>
                <Error Condition="'$(BuildVersion)' == ''"
                       Text="BuildVersion must be provided by the Fallout publish pipeline."/>
                <Error Condition="'$(RuntimeIdentifier)' == ''"
                       Text="RuntimeIdentifier must be provided by the Fallout publish pipeline."/>
                <Error Condition="'$(Platform)' != 'x64' And '$(Platform)' != 'arm64'"
                       Text="Platform must be x64 or arm64, but was '$(Platform)'."/>
                <Error Condition="'$(InstallerScope)' != 'perMachineOrUser' And '$(InstallerScope)' != 'perUser' And '$(InstallerScope)' != 'perMachine'"
                       Text="InstallerScope must be perMachineOrUser, perUser, or perMachine, but was '$(InstallerScope)'."/>
                <Error Condition="'$(InstallerPathRegistration)' != '' And '$(InstallerPathRegistrationMode)' == ''"
                       Text="InstallerPathRegistration must be Register, UserDefaultNo, or UserDefaultYes, but was '$(InstallerPathRegistration)'."/>
                <Error Condition="!Exists('$(PublishDirectory)')"
                       Text="PublishDirectory '$(PublishDirectory)' does not exist."/>
                <Error Condition="!Exists('$(PublishDirectory)\$(ApplicationExecutableName).exe')"
                       Text="Application executable '$(PublishDirectory)\$(ApplicationExecutableName).exe' does not exist."/>
                <Error Condition="!Exists('$(ApplicationIcon)')"
                       Text="Application icon '$(ApplicationIcon)' does not exist."/>
                <Error Condition="!Exists('$(LicenseFile)')"
                       Text="Installer license '$(LicenseFile)' does not exist."/>
            </Target>

            <!-- Every signable binary in the payload, which for a self-contained publish replaces the signatures
                 the runtime binaries ship with. Redefine this item to narrow the set, for example to
                 $(PublishDirectory)\$(ApplicationExecutableName).exe for the entry executable alone. -->
            <ItemGroup Condition="'$(SignOutput)' == 'true'">
                <InstallerPayloadToSign Include="$(PublishDirectory)\**\*.exe;$(PublishDirectory)\**\*.dll"/>
            </ItemGroup>

            <Target Name="SignInstallerPayload" BeforeTargets="CoreCompile"
                    Condition="'$(SignOutput)' == 'true'">
                <Exec Command="&quot;$(SignToolPath)&quot; sign /sha1 &quot;$(AuthenticodeCertificateThumbprint)&quot; /fd SHA256 /tr &quot;$(AuthenticodeTimestampUrl)&quot; /td SHA256 /d &quot;$(ApplicationName)&quot; /du &quot;$(RepositoryUrl)&quot; &quot;%(InstallerPayloadToSign.FullPath)&quot;"/>
            </Target>

            <Target Name="SignMsi" Condition="'$(SignOutput)' == 'true'">
                <Exec Command="&quot;$(SignToolPath)&quot; sign /sha1 &quot;$(AuthenticodeCertificateThumbprint)&quot; /fd SHA256 /tr &quot;$(AuthenticodeTimestampUrl)&quot; /td SHA256 /d &quot;$(ApplicationName)&quot; /du &quot;$(RepositoryUrl)&quot; &quot;%(SignMsi.FullPath)&quot;"/>
            </Target>

        </Project>

        """;

    private const string PackageTemplate = """
        <Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"
             xmlns:ui="http://wixtoolset.org/schemas/v4/wxs/ui"
             xmlns:util="http://wixtoolset.org/schemas/v4/wxs/util">
            <?define InstallerRegistryKey = "Software\$(var.Company)\$(var.ApplicationName)\Installer" ?>
            <?define ApplicationCapabilitiesRegistryKey = "Software\$(var.Company)\$(var.ApplicationName)\Capabilities" ?>
            <?if $(var.InstallerScope) = "perMachineOrUser" ?>
            <?define PackageScope = "perUserOrMachine" ?>
            <?else ?>
            <?define PackageScope = "$(var.InstallerScope)" ?>
            <?endif ?>
            <Package Name="$(var.ApplicationName)"
                     Manufacturer="$(var.Company)"
                     Version="$(var.BuildVersion)"
                     UpgradeCode="$(var.UpgradeCode)"
                     Language="1033"
                     Scope="$(var.PackageScope)"
                     Compressed="yes">
                <!-- AllowDowngrades also makes same-version packages related major upgrades. It forces
                     RemoveExistingProducts before InstallInitialize, so the previous version is removed
                     outside this installation's rollback transaction. -->
                <MajorUpgrade AllowDowngrades="yes"/>
                <!-- Always install every file regardless of its version. By default, a file older than the installed one
                     is skipped and then deleted along with the previous version, leaving it missing. This affects
                     downgrades and wrongly versioned files, such as System.IO.Compression.Native.dll, which .NET 6
                     shipped as v42.42.42.42. -->
                <Property Id="REINSTALLMODE" Value="amus"/>
                <SummaryInformation Description="$(var.Description)"
                                    Keywords="$(var.Keywords)"
                                    Comments="$(var.Copyright)"/>
                <MediaTemplate EmbedCab="yes"/>
                <util:QueryNativeMachine/>
                <Launch Condition='Installed OR WIX_UPGRADE_DETECTED OR ("$(sys.BUILDARCH)" ~= "x64" IMP WIX_NATIVE_MACHINE = 34404)'
                        Message="This x64 installer cannot be installed on an ARM64 device. Use the ARM64 installer instead."/>
                <?if $(var.InstallerScope) = "perMachine" ?>
                <Property Id="INSTALLSCOPE" Value="perMachine" Secure="yes"/>
                <?else ?>
                <Property Id="INSTALLSCOPE" Value="perUser" Secure="yes"/>
                <?endif ?>
                <Property Id="SHORTCUTS_UI_COMPLETE" Secure="yes"/>
                <Property Id="INSTALLFOLDER" Secure="yes"/>
                <?ifdef DefaultStartMenuShortcut ?>
                <Property Id="CREATESTARTMENUSHORTCUT" Value="$(var.DefaultStartMenuShortcut)" Secure="yes"/>
                <?else ?>
                <Property Id="CREATESTARTMENUSHORTCUT" Value="1" Secure="yes"/>
                <?endif ?>
                <?ifdef DefaultDesktopShortcut ?>
                <Property Id="CREATEDESKTOPSHORTCUT" Value="$(var.DefaultDesktopShortcut)" Secure="yes"/>
                <?else ?>
                <Property Id="CREATEDESKTOPSHORTCUT" Value="1" Secure="yes"/>
                <?endif ?>
                <Property Id="WIXUI_EXITDIALOGOPTIONALCHECKBOXTEXT" Value="Start program after install"/>
                <Property Id="WIXUI_EXITDIALOGOPTIONALCHECKBOX" Value="1"/>

                <!-- Restore the directory chosen by the previous installation before the UI is shown. -->
                <Property Id="MACHINEINSTALLFOLDER" Secure="yes">
                    <RegistrySearch Id="SearchMachineInstallLocation"
                                    Root="HKLM"
                                    Key="$(var.InstallerRegistryKey)"
                                    Name="InstallLocation"
                                    Type="raw"/>
                </Property>
                <Property Id="USERINSTALLFOLDER" Secure="yes">
                    <RegistrySearch Id="SearchUserInstallLocation"
                                    Root="HKCU"
                                    Key="$(var.InstallerRegistryKey)"
                                    Name="InstallLocation"
                                    Type="raw"/>
                </Property>
                <Property Id="MACHINEPROGRAMFILESFOLDER" Secure="yes">
                    <RegistrySearch Id="SearchMachineProgramFilesFolder"
                                    Root="HKLM"
                                    Key="SOFTWARE\Microsoft\Windows\CurrentVersion"
                                    Name="ProgramW6432Dir"
                                    Type="raw"
                                    Bitness="always64"/>
                </Property>

                <?if $(var.InstallerScope) = "perMachineOrUser" ?>
                <SetProperty Id="INSTALLSCOPE" Action="Set_INSTALLSCOPE_PerUser" Value="perUser"
                             After="AppSearch" Sequence="ui"
                             Condition="USERINSTALLFOLDER AND NOT MACHINEINSTALLFOLDER"/>
                <SetProperty Id="INSTALLSCOPE" Action="Set_INSTALLSCOPE_PerMachine" Value="perMachine"
                             After="Set_INSTALLSCOPE_PerUser" Sequence="ui"
                             Condition="MACHINEINSTALLFOLDER AND NOT USERINSTALLFOLDER"/>
                <?endif ?>
                <SetProperty Id="INSTALLFOLDER" Action="Set_INSTALLFOLDER_User_Default_Execute"
                             Value="[LocalAppDataFolder]Programs\$(var.ApplicationName)"
                             Before="CostFinalize" Sequence="execute"
                             Condition="NOT Installed AND NOT INSTALLFOLDER AND NOT ALLUSERS AND NOT USERINSTALLFOLDER"/>
                <SetProperty Id="INSTALLFOLDER" Action="Set_INSTALLFOLDER_User_Execute" Value="[USERINSTALLFOLDER]"
                             Before="CostFinalize" Sequence="execute"
                             Condition="NOT Installed AND NOT INSTALLFOLDER AND NOT ALLUSERS AND USERINSTALLFOLDER"/>
                <SetProperty Id="INSTALLFOLDER" Action="Set_INSTALLFOLDER_Machine_Execute" Value="[MACHINEINSTALLFOLDER]"
                             Before="CostFinalize" Sequence="execute"
                             Condition="NOT Installed AND NOT INSTALLFOLDER AND ALLUSERS AND MACHINEINSTALLFOLDER"/>

                <?ifdef InstallerPathRegistration ?>
                <?if $(var.InstallerPathRegistration) = "Register" ?>
                <Property Id="PATHREGISTRATIONSTATE" Value="1" Secure="yes"/>
                <?else ?>
                <Property Id="PATHREGISTRATION_USER_REG" Secure="yes">
                    <RegistrySearch Id="SearchUserPathRegistration"
                                    Root="HKCU"
                                    Key="$(var.InstallerRegistryKey)"
                                    Name="PathRegistration"
                                    Type="raw"/>
                </Property>
                <Property Id="PATHREGISTRATION_MACHINE_REG" Secure="yes">
                    <RegistrySearch Id="SearchMachinePathRegistration"
                                    Root="HKLM"
                                    Key="$(var.InstallerRegistryKey)"
                                    Name="PathRegistration"
                                    Type="raw"/>
                </Property>
                <?if $(var.InstallerPathRegistration) = "UserDefaultYes" ?>
                <Property Id="REGISTERINSTALLPATH" Value="1" Secure="yes"/>
                <Property Id="PATHREGISTRATIONSTATE" Value="1" Secure="yes"/>
                <?else ?>
                <Property Id="REGISTERINSTALLPATH" Secure="yes"/>
                <Property Id="PATHREGISTRATIONSTATE" Value="0" Secure="yes"/>
                <?endif ?>
                <SetProperty Id="REGISTERINSTALLPATH" Action="Set_REGISTERINSTALLPATH_Checked"
                             Value="1" After="AppSearch" Sequence="ui"
                             Condition="PATHREGISTRATION_USER_REG = &quot;#1&quot; OR PATHREGISTRATION_MACHINE_REG = &quot;#1&quot;"/>
                <SetProperty Id="REGISTERINSTALLPATH" Action="Set_REGISTERINSTALLPATH_Unchecked"
                             Value="{}" After="AppSearch" Sequence="ui"
                             Condition="PATHREGISTRATION_USER_REG = &quot;#0&quot; OR PATHREGISTRATION_MACHINE_REG = &quot;#0&quot;"/>
                <Property Id="PATHREGISTRATION_UI_COMPLETE" Secure="yes"/>
                <SetProperty Id="PATHREGISTRATIONSTATE" Action="Set_PATHREGISTRATIONSTATE_Checked_Execute"
                             Value="1" After="AppSearch" Sequence="execute"
                             Condition="NOT PATHREGISTRATION_UI_COMPLETE AND (PATHREGISTRATION_USER_REG = &quot;#1&quot; OR PATHREGISTRATION_MACHINE_REG = &quot;#1&quot;)"/>
                <SetProperty Id="PATHREGISTRATIONSTATE" Action="Set_PATHREGISTRATIONSTATE_Unchecked_Execute"
                             Value="0" After="Set_PATHREGISTRATIONSTATE_Checked_Execute" Sequence="execute"
                             Condition="NOT PATHREGISTRATION_UI_COMPLETE AND (PATHREGISTRATION_USER_REG = &quot;#0&quot; OR PATHREGISTRATION_MACHINE_REG = &quot;#0&quot;)"/>
                <?endif ?>
                <?endif ?>

                <Property Id="STARTMENUSHORTCUT_USER_REG" Secure="yes">
                    <RegistrySearch Id="SearchUserStartMenuShortcut"
                                    Root="HKCU"
                                    Key="$(var.InstallerRegistryKey)"
                                    Name="StartMenuShortcut"
                                    Type="raw"/>
                </Property>
                <Property Id="STARTMENUSHORTCUT_MACHINE_REG" Secure="yes">
                    <RegistrySearch Id="SearchMachineStartMenuShortcut"
                                    Root="HKLM"
                                    Key="$(var.InstallerRegistryKey)"
                                    Name="StartMenuShortcut"
                                    Type="raw"/>
                </Property>
                <Property Id="DESKTOPSHORTCUT_USER_REG" Secure="yes">
                    <RegistrySearch Id="SearchUserDesktopShortcut"
                                    Root="HKCU"
                                    Key="$(var.InstallerRegistryKey)"
                                    Name="DesktopShortcut"
                                    Type="raw"/>
                </Property>
                <Property Id="DESKTOPSHORTCUT_MACHINE_REG" Secure="yes">
                    <RegistrySearch Id="SearchMachineDesktopShortcut"
                                    Root="HKLM"
                                    Key="$(var.InstallerRegistryKey)"
                                    Name="DesktopShortcut"
                                    Type="raw"/>
                </Property>

                <SetProperty Id="CREATESTARTMENUSHORTCUT" Action="Set_CREATESTARTMENUSHORTCUT_Checked"
                             Value="1" After="AppSearch" Sequence="ui"
                             Condition="STARTMENUSHORTCUT_USER_REG = &quot;#1&quot; OR STARTMENUSHORTCUT_MACHINE_REG = &quot;#1&quot;"/>
                <SetProperty Id="CREATESTARTMENUSHORTCUT" Action="Set_CREATESTARTMENUSHORTCUT_Unchecked"
                             Value="{}" After="Set_CREATESTARTMENUSHORTCUT_Checked" Sequence="ui"
                             Condition="STARTMENUSHORTCUT_USER_REG = &quot;#0&quot; OR STARTMENUSHORTCUT_MACHINE_REG = &quot;#0&quot; OR ((WIX_UPGRADE_DETECTED OR Installed) AND NOT STARTMENUSHORTCUT_USER_REG AND NOT STARTMENUSHORTCUT_MACHINE_REG)"/>
                <SetProperty Id="CREATESTARTMENUSHORTCUT" Action="Set_CREATESTARTMENUSHORTCUT_Checked_Execute"
                             Value="1" After="AppSearch" Sequence="execute"
                             Condition="NOT SHORTCUTS_UI_COMPLETE AND (STARTMENUSHORTCUT_USER_REG = &quot;#1&quot; OR STARTMENUSHORTCUT_MACHINE_REG = &quot;#1&quot;)"/>
                <SetProperty Id="CREATESTARTMENUSHORTCUT" Action="Set_CREATESTARTMENUSHORTCUT_Unchecked_Execute"
                             Value="{}" After="Set_CREATESTARTMENUSHORTCUT_Checked_Execute" Sequence="execute"
                             Condition="NOT SHORTCUTS_UI_COMPLETE AND (STARTMENUSHORTCUT_USER_REG = &quot;#0&quot; OR STARTMENUSHORTCUT_MACHINE_REG = &quot;#0&quot; OR ((WIX_UPGRADE_DETECTED OR Installed) AND NOT STARTMENUSHORTCUT_USER_REG AND NOT STARTMENUSHORTCUT_MACHINE_REG))"/>

                <SetProperty Id="CREATEDESKTOPSHORTCUT" Action="Set_CREATEDESKTOPSHORTCUT_Checked"
                             Value="1" After="AppSearch" Sequence="ui"
                             Condition="DESKTOPSHORTCUT_USER_REG = &quot;#1&quot; OR DESKTOPSHORTCUT_MACHINE_REG = &quot;#1&quot;"/>
                <SetProperty Id="CREATEDESKTOPSHORTCUT" Action="Set_CREATEDESKTOPSHORTCUT_Unchecked"
                             Value="{}" After="Set_CREATEDESKTOPSHORTCUT_Checked" Sequence="ui"
                             Condition="DESKTOPSHORTCUT_USER_REG = &quot;#0&quot; OR DESKTOPSHORTCUT_MACHINE_REG = &quot;#0&quot; OR ((WIX_UPGRADE_DETECTED OR Installed) AND NOT DESKTOPSHORTCUT_USER_REG AND NOT DESKTOPSHORTCUT_MACHINE_REG)"/>
                <SetProperty Id="CREATEDESKTOPSHORTCUT" Action="Set_CREATEDESKTOPSHORTCUT_Checked_Execute"
                             Value="1" After="AppSearch" Sequence="execute"
                             Condition="NOT SHORTCUTS_UI_COMPLETE AND (DESKTOPSHORTCUT_USER_REG = &quot;#1&quot; OR DESKTOPSHORTCUT_MACHINE_REG = &quot;#1&quot;)"/>
                <SetProperty Id="CREATEDESKTOPSHORTCUT" Action="Set_CREATEDESKTOPSHORTCUT_Unchecked_Execute"
                             Value="{}" After="Set_CREATEDESKTOPSHORTCUT_Checked_Execute" Sequence="execute"
                             Condition="NOT SHORTCUTS_UI_COMPLETE AND (DESKTOPSHORTCUT_USER_REG = &quot;#0&quot; OR DESKTOPSHORTCUT_MACHINE_REG = &quot;#0&quot; OR ((WIX_UPGRADE_DETECTED OR Installed) AND NOT DESKTOPSHORTCUT_USER_REG AND NOT DESKTOPSHORTCUT_MACHINE_REG))"/>

                <?ifndef LaunchApplicationArguments ?>
                <?define LaunchApplicationArguments = "" ?>
                <?endif ?>
                <CustomAction Id="LaunchApplication" FileRef="MainExecutable" ExeCommand="$(var.LaunchApplicationArguments)"
                              Execute="immediate" Impersonate="yes" Return="asyncNoWait"/>

                <Icon Id="ProductIcon.ico" SourceFile="$(var.ApplicationIcon)"/>
                <Property Id="ARPPRODUCTICON" Value="ProductIcon.ico"/>
                <Property Id="ARPURLINFOABOUT" Value="$(var.RepositoryUrl)"/>
                <Property Id="ARPHELPLINK" Value="$(var.RepositoryUrl)/issues"/>
                <SetProperty Id="ARPINSTALLLOCATION" Value="[INSTALLFOLDER]" After="CostFinalize"/>

                <StandardDirectory Id="ProgramFiles6432Folder">
                    <Directory Id="INSTALLFOLDER" Name="$(var.ApplicationName)">
                        <Component Id="MainExecutableComponent" Guid="*">
                            <File Id="MainExecutable"
                                  Source="!(bindpath.Publish)\$(var.ApplicationExecutableName).exe"
                                  KeyPath="yes"/>
                        </Component>
                        <Component Id="InstalledStateRegistryComponent" Guid="*">
                            <RemoveRegistryValue Root="HKMU"
                                                 Key="$(var.InstallerRegistryKey)"
                                                 Name="ScopedInstallLocation"/>
                            <RegistryKey Root="HKMU" Key="$(var.InstallerRegistryKey)" ForceDeleteOnUninstall="yes">
                                <RegistryValue Name="ProductCode" Type="string" Value="[ProductCode]" KeyPath="yes"/>
                                <RegistryValue Name="Version" Type="string" Value="$(var.BuildVersion)"/>
                                <RegistryValue Name="Architecture" Type="string" Value="$(var.Platform)"/>
                                <RegistryValue Name="InstallLocation" Type="string" Value="[INSTALLFOLDER]"/>
                                <RegistryValue Name="ExecutablePath" Type="string"
                                               Value="[INSTALLFOLDER]$(var.ApplicationExecutableName).exe"/>
                            </RegistryKey>
                        </Component>

                        <?ifdef InstallerPathRegistration ?>
                        <!-- Persist the PATH checkbox independently from the PATH component so unchecked choices survive upgrades. -->
                        <Component Id="PathRegistrationStateComponent" Guid="*">
                            <RegistryValue Root="HKMU" Key="$(var.InstallerRegistryKey)"
                                           Name="PathRegistration" Type="integer" Value="[PATHREGISTRATIONSTATE]"
                                           KeyPath="yes"/>
                        </Component>
                        <Component Id="UserPathEnvironmentComponent" Guid="*"
                                   Condition="NOT ALLUSERS AND PATHREGISTRATIONSTATE = 1"
                                   Transitive="yes">
                            <Environment Id="AddUserInstallPath" Name="PATH" Action="set" Part="last"
                                         System="no" Value="[INSTALLFOLDER]"/>
                            <RegistryValue Root="HKMU" Key="$(var.InstallerRegistryKey)"
                                           Name="UserPathEnvironment" Type="integer" Value="1" KeyPath="yes"/>
                        </Component>
                        <Component Id="MachinePathEnvironmentComponent" Guid="*"
                                   Condition="ALLUSERS AND PATHREGISTRATIONSTATE = 1"
                                   Transitive="yes">
                            <Environment Id="AddMachineInstallPath" Name="PATH" Action="set" Part="last"
                                         System="yes" Value="[INSTALLFOLDER]"/>
                            <RegistryValue Root="HKMU" Key="$(var.InstallerRegistryKey)"
                                           Name="MachinePathEnvironment" Type="integer" Value="1" KeyPath="yes"/>
                        </Component>
                        <?endif ?>

                        <!-- HKMU and the shell-folder properties resolve from the package's selected install context. -->
                        <Component Id="StartMenuShortcutComponent" Guid="*"
                                   Condition="CREATESTARTMENUSHORTCUT = 1" Transitive="yes">
                            <Shortcut Id="StartMenuShortcut" Directory="ApplicationProgramsFolder"
                                       Name="$(var.ApplicationName)" Target="[INSTALLFOLDER]$(var.ApplicationExecutableName).exe"
                                       WorkingDirectory="INSTALLFOLDER"/>
                            <Shortcut Id="StartMenuUninstallShortcut" Directory="ApplicationProgramsFolder"
                                       Name="Uninstall $(var.ApplicationName)" Target="[System64Folder]msiexec.exe"
                                       Description="Uninstalls $(var.ApplicationName) and all of its components"
                                       Arguments="/x [ProductCode]"
                                       Icon="ProductIcon.ico" IconIndex="0"/>
                            <RegistryValue Root="HKMU" Key="$(var.InstallerRegistryKey)"
                                           Name="StartMenuShortcut" Type="integer" Value="1" KeyPath="yes"/>
                            <RemoveFolder Id="RemoveApplicationProgramsFolder"
                                          Directory="ApplicationProgramsFolder"
                                          On="uninstall"/>
                        </Component>

                        <Component Id="DesktopShortcutComponent" Guid="*"
                                   Condition="CREATEDESKTOPSHORTCUT = 1" Transitive="yes">
                            <Shortcut Id="DesktopShortcut" Directory="DesktopFolder"
                                       Name="$(var.ApplicationName)" Target="[INSTALLFOLDER]$(var.ApplicationExecutableName).exe"
                                       WorkingDirectory="INSTALLFOLDER"/>
                            <RegistryValue Root="HKMU" Key="$(var.InstallerRegistryKey)"
                                           Name="DesktopShortcut" Type="integer" Value="1" KeyPath="yes"/>
                        </Component>

                        <?ifdef FileAssociations ?>
                        <Component Id="FileAssociationsCapabilityComponent" Guid="*">
                            <RegistryKey Root="HKMU" Key="Software\RegisteredApplications">
                                <RegistryValue Name="$(var.ApplicationName)" Value="$(var.ApplicationCapabilitiesRegistryKey)" Type="string" KeyPath="yes"/>
                            </RegistryKey>
                            <RegistryKey Root="HKMU" Key="$(var.ApplicationCapabilitiesRegistryKey)">
                                <RegistryValue Name="ApplicationName" Value="$(var.ApplicationName)" Type="string"/>
                                <RegistryValue Name="ApplicationDescription" Value="$(var.Description)" Type="string"/>
                            </RegistryKey>
                            <?foreach Ext in $(var.FileAssociations) ?>
                            <RegistryKey Root="HKMU" Key="$(var.ApplicationCapabilitiesRegistryKey)\FileAssociations">
                                <RegistryValue Name="$(var.Ext)" Value="$(var.ApplicationName)$(var.Ext)" Type="string"/>
                            </RegistryKey>
                            <RegistryKey Root="HKMU" Key="Software\Classes\$(var.ApplicationName)$(var.Ext)">
                                <RegistryValue Value="$(var.ApplicationName) $(var.Ext) File" Type="string"/>
                                <RegistryValue Name="FriendlyTypeName" Value="$(var.ApplicationName) $(var.Ext) File" Type="string"/>
                                <RegistryKey Key="DefaultIcon">
                                    <RegistryValue Value="[INSTALLFOLDER]$(var.ApplicationExecutableName).exe,0" Type="string"/>
                                </RegistryKey>
                                <RegistryKey Key="shell\open\command">
                                    <RegistryValue Value="&quot;[INSTALLFOLDER]$(var.ApplicationExecutableName).exe&quot; &quot;%1&quot;" Type="string"/>
                                </RegistryKey>
                            </RegistryKey>
                            <RegistryKey Root="HKMU" Key="Software\Classes\$(var.Ext)\OpenWithProgids">
                                <RegistryValue Name="$(var.ApplicationName)$(var.Ext)" Value="" Type="string"/>
                            </RegistryKey>
                            <?endforeach ?>
                        </Component>
                        <?endif ?>

                        <?ifdef UrlSchemes ?>
                        <Component Id="UrlSchemesCapabilityComponent" Guid="*">
                            <RegistryKey Root="HKMU" Key="Software\RegisteredApplications">
                                <RegistryValue Name="$(var.ApplicationName) Protocols" Value="$(var.ApplicationCapabilitiesRegistryKey)" Type="string" KeyPath="yes"/>
                            </RegistryKey>
                            <RegistryKey Root="HKMU" Key="$(var.ApplicationCapabilitiesRegistryKey)\URLAssociations">
                                <?foreach Scheme in $(var.UrlSchemes) ?>
                                <RegistryValue Name="$(var.Scheme)" Value="$(var.ApplicationName).$(var.Scheme)" Type="string"/>
                                <?endforeach ?>
                            </RegistryKey>
                            <?foreach Scheme in $(var.UrlSchemes) ?>
                            <RegistryKey Root="HKMU" Key="Software\Classes\$(var.ApplicationName).$(var.Scheme)">
                                <RegistryValue Value="URL:$(var.ApplicationName) Protocol" Type="string"/>
                                <RegistryValue Name="URL Protocol" Value="" Type="string"/>
                                <RegistryKey Key="DefaultIcon">
                                    <RegistryValue Value="[INSTALLFOLDER]$(var.ApplicationExecutableName).exe,0" Type="string"/>
                                </RegistryKey>
                                <RegistryKey Key="shell\open\command">
                                    <RegistryValue Value="&quot;[INSTALLFOLDER]$(var.ApplicationExecutableName).exe&quot; &quot;%1&quot;" Type="string"/>
                                </RegistryKey>
                            </RegistryKey>
                            <RegistryKey Root="HKMU" Key="Software\Classes\$(var.Scheme)">
                                <RegistryValue Value="URL:$(var.ApplicationName) Protocol" Type="string"/>
                                <RegistryValue Name="URL Protocol" Value="" Type="string"/>
                                <RegistryKey Key="DefaultIcon">
                                    <RegistryValue Value="[INSTALLFOLDER]$(var.ApplicationExecutableName).exe,0" Type="string"/>
                                </RegistryKey>
                                <RegistryKey Key="shell\open\command">
                                    <RegistryValue Value="&quot;[INSTALLFOLDER]$(var.ApplicationExecutableName).exe&quot; &quot;%1&quot;" Type="string"/>
                                </RegistryKey>
                            </RegistryKey>
                            <?endforeach ?>
                        </Component>
                        <?endif ?>

                        <?ifdef ContextMenuOpenWith ?>
                        <Component Id="ContextMenuOpenWithComponent" Guid="*">
                            <RegistryKey Root="HKMU" Key="Software\Classes\*\shell\$(var.ApplicationName)"
                                         ForceCreateOnInstall="yes" ForceDeleteOnUninstall="yes">
                                <?ifdef ContextMenuOpenWithTitle ?>
                                <RegistryValue Value="$(var.ContextMenuOpenWithTitle)" Type="string" KeyPath="yes"/>
                                <?else ?>
                                <RegistryValue Value="Open with $(var.ApplicationName)" Type="string" KeyPath="yes"/>
                                <?endif ?>
                                <RegistryValue Name="Icon" Value="[INSTALLFOLDER]$(var.ApplicationExecutableName).exe" Type="string"/>
                                <RegistryValue Name="Position" Value="Top" Type="string"/>
                                <?ifdef ContextMenuOpenWithAppliesTo ?>
                                <RegistryValue Name="AppliesTo" Value="$(var.ContextMenuOpenWithAppliesTo)" Type="string"/>
                                <?endif ?>
                                <RegistryKey Key="command" ForceCreateOnInstall="yes" ForceDeleteOnUninstall="yes">
                                    <?ifdef ContextMenuOpenWithCommandArgs ?>
                                    <RegistryValue Value="&quot;[INSTALLFOLDER]$(var.ApplicationExecutableName).exe&quot; $(var.ContextMenuOpenWithCommandArgs)" Type="string"/>
                                    <?else ?>
                                    <RegistryValue Value="&quot;[INSTALLFOLDER]$(var.ApplicationExecutableName).exe&quot; &quot;%1&quot;" Type="string"/>
                                    <?endif ?>
                                </RegistryKey>
                            </RegistryKey>
                            <RegistryValue Root="HKMU" Key="$(var.InstallerRegistryKey)"
                                           Name="ContextMenuOpenWith" Type="integer" Value="1"/>
                        </Component>
                        <?endif ?>

                        <Files Include="!(bindpath.Publish)\**">
                            <Exclude Files="!(bindpath.Publish)\$(var.ApplicationExecutableName).exe"/>
                        </Files>
                    </Directory>
                </StandardDirectory>

                <StandardDirectory Id="ProgramMenuFolder">
                    <Directory Id="ApplicationProgramsFolder" Name="$(var.ApplicationName)"/>
                </StandardDirectory>

                <ui:WixUI Id="WixUI_InstallDir" InstallDirectory="INSTALLFOLDER"/>
                <UI>
                    <Publish Dialog="LicenseAgreementDlg" Control="Next" Event="NewDialog"
                             Value="InstallOptionsDlg" Order="2" Condition="LicenseAccepted = &quot;1&quot;"/>
                    <Publish Dialog="InstallDirDlg" Control="Back" Event="NewDialog"
                             Value="InstallOptionsDlg" Order="2" Condition="NOT Installed"/>
                    <!-- Mirror the built-in show condition of the checkbox so it is never shown but inert. -->
                    <Publish Dialog="ExitDialog" Control="Finish" Event="DoAction" Value="LaunchApplication"
                             Order="1"
                             Condition="WIXUI_EXITDIALOGOPTIONALCHECKBOX = 1 AND NOT Installed"/>
                    <Dialog Id="InstallOptionsDlg" Width="370" Height="270" Title="[ProductName] v[ProductVersion] Setup">
                        <Control Id="BannerBitmap" Type="Bitmap" X="0" Y="0" Width="370" Height="44"
                                 TabSkip="yes" Text="!(loc.InstallDirDlgBannerBitmap)"/>
                        <Control Id="BannerLine" Type="Line" X="0" Y="44" Width="370" Height="0"/>
                        <Control Id="Title" Type="Text" X="15" Y="15" Width="280" Height="20"
                                 Transparent="yes" NoPrefix="yes" Text="{\WixUI_Font_Title}Installation options"/>
                        <?if $(var.InstallerScope) = "perMachineOrUser" ?>
                        <Control Id="InstallScope" Type="RadioButtonGroup" X="20" Y="60" Width="330" Height="45"
                                 Property="INSTALLSCOPE"
                                 DisableCondition="WIX_UPGRADE_DETECTED OR Installed" EnableCondition="NOT WIX_UPGRADE_DETECTED AND NOT Installed">
                            <RadioButtonGroup Property="INSTALLSCOPE">
                                <RadioButton Value="perMachine" X="0" Y="0" Width="310" Height="16"
                                             Text="Install for all users (requires administrator privileges)"/>
                                <RadioButton Value="perUser" X="0" Y="22" Width="310" Height="16"
                                             Text="Install only for me"/>
                            </RadioButtonGroup>
                        </Control>
                        <?elseif $(var.InstallerScope) = "perUser" ?>
                        <Control Id="InstallScopeFixed" Type="Text" X="20" Y="65" Width="330" Height="30"
                                 Text="This application will be installed only for the current user."/>
                        <?else ?>
                        <Control Id="InstallScopeFixed" Type="Text" X="20" Y="65" Width="330" Height="30"
                                 Text="This application will be installed for all users and requires administrator privileges."/>
                        <?endif ?>
                        <Control Id="StartMenu" Type="CheckBox" X="20" Y="125" Width="330" Height="18"
                                 Property="CREATESTARTMENUSHORTCUT" CheckBoxValue="1" Text="Create Start menu shortcut"/>
                        <Control Id="Desktop" Type="CheckBox" X="20" Y="155" Width="330" Height="18"
                                 Property="CREATEDESKTOPSHORTCUT" CheckBoxValue="1" Text="Create Desktop shortcut"/>
                        <?ifdef InstallerPathRegistration ?>
                        <?if $(var.InstallerPathRegistration) != "Register" ?>
                        <Control Id="RegisterInstallPath" Type="CheckBox" X="20" Y="185" Width="330" Height="18"
                                 Property="REGISTERINSTALLPATH" CheckBoxValue="1"
                                 Text="Add installation directory to PATH"/>
                        <?endif ?>
                        <?endif ?>
                        <Control Id="BottomLine" Type="Line" X="0" Y="234" Width="370" Height="0"/>
                        <Control Id="Back" Type="PushButton" X="180" Y="243" Width="56" Height="17" Text="!(loc.WixUIBack)">
                            <Publish Event="NewDialog" Value="LicenseAgreementDlg"/>
                        </Control>
                        <Control Id="Next" Type="PushButton" X="236" Y="243" Width="56" Height="17" Default="yes"
                                 Text="!(loc.WixUINext)">
                            <?if $(var.InstallerScope) = "perMachineOrUser" ?>
                            <Publish Property="ALLUSERS" Value="2" Order="2"
                                     Condition="INSTALLSCOPE = &quot;perUser&quot;"/>
                            <Publish Property="MSIINSTALLPERUSER" Value="1" Order="3"
                                     Condition="INSTALLSCOPE = &quot;perUser&quot;"/>
                            <Publish Property="ALLUSERS" Value="2" Order="4"
                                     Condition="INSTALLSCOPE = &quot;perMachine&quot;"/>
                            <Publish Property="MSIINSTALLPERUSER" Value="{}" Order="5"
                                     Condition="INSTALLSCOPE = &quot;perMachine&quot;"/>
                            <?endif ?>
                            <Publish Property="INSTALLFOLDER" Value="[USERINSTALLFOLDER]" Order="6"
                                     Condition="INSTALLSCOPE = &quot;perUser&quot; AND USERINSTALLFOLDER"/>
                            <Publish Property="INSTALLFOLDER" Value="[LocalAppDataFolder]Programs\$(var.ApplicationName)"
                                     Order="7"
                                     Condition="INSTALLSCOPE = &quot;perUser&quot; AND NOT USERINSTALLFOLDER"/>
                            <Publish Property="INSTALLFOLDER" Value="[MACHINEINSTALLFOLDER]" Order="8"
                                     Condition="INSTALLSCOPE = &quot;perMachine&quot; AND MACHINEINSTALLFOLDER"/>
                            <Publish Property="INSTALLFOLDER" Value="[MACHINEPROGRAMFILESFOLDER]\$(var.ApplicationName)"
                                     Order="9"
                                     Condition="INSTALLSCOPE = &quot;perMachine&quot; AND NOT MACHINEINSTALLFOLDER"/>
                            <Publish Property="SHORTCUTS_UI_COMPLETE" Value="1" Order="10"/>
                            <?ifdef InstallerPathRegistration ?>
                            <?if $(var.InstallerPathRegistration) != "Register" ?>
                            <Publish Property="PATHREGISTRATION_UI_COMPLETE" Value="1" Order="11"/>
                            <Publish Property="PATHREGISTRATIONSTATE" Value="1" Order="12"
                                     Condition="REGISTERINSTALLPATH = 1"/>
                            <Publish Property="PATHREGISTRATIONSTATE" Value="0" Order="13"
                                     Condition="NOT REGISTERINSTALLPATH"/>
                            <?endif ?>
                            <?endif ?>
                            <Publish Event="NewDialog" Value="InstallDirDlg" Order="14"/>
                        </Control>
                        <Control Id="Cancel" Type="PushButton" X="304" Y="243" Width="56" Height="17" Cancel="yes"
                                 Text="!(loc.WixUICancel)">
                            <Publish Event="SpawnDialog" Value="CancelDlg"/>
                        </Control>
                    </Dialog>
                </UI>
                <WixVariable Id="WixUILicenseRtf" Value="$(var.LicenseFile)"/>
                <?ifdef InstallerDialogImage ?>
                <WixVariable Id="WixUIDialogBmp" Value="$(var.InstallerDialogImage)"/>
                <?endif ?>
                <?ifdef InstallerBannerImage ?>
                <WixVariable Id="WixUIBannerBmp" Value="$(var.InstallerBannerImage)"/>
                <?endif ?>
            </Package>
        </Wix>

        """;

    private const string LocalizationTemplate = """
        <WixLocalization xmlns="http://wixtoolset.org/schemas/v4/wxl" Culture="en-US">
            <String Id="BrowseDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="CancelDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="DiskCostDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="ErrorDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="ExitDialog_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="FatalError_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="FilesInUse_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="MsiRMFilesInUse_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="InstallDirDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="InvalidDirDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="LicenseAgreementDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="MaintenanceWelcomeDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="MaintenanceTypeDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="PrepareDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="ProgressDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="ResumeDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="UserExit_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="VerifyReadyDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="WelcomeDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
            <String Id="WaitForCostingDlg_Title" Value="[ProductName] v[ProductVersion] Setup"/>
        </WixLocalization>

        """;

    private const string LicenseTemplate = """
        {\rtf1\ansi\deff0
        {\fonttbl{\f0 Segoe UI;}}
        \fs18
        \b {{SOFTWARE_NAME}} License\b0\par
        \par
        {{COPYRIGHT}}\par
        \par
        This is a placeholder license generated by the Fallout build pipeline. Replace the contents of this file with the license the installer must display before installation.\par
        \par
        The wizard shows this document on its license agreement page, so keep the file in Rich Text Format.\par
        }

        """;

    private const string ReadmeTemplate = """
        # Installer

        `{{PROJECT_NAME}}.wixproj` was scaffolded by the Fallout `GenerateWindowsWixInstaller` target. The publish
        pipeline builds it once per Windows runtime identifier and passes every value it needs:

        | Property | Source |
        | --- | --- |
        | `PublishDirectory` | The staged, published payload for the runtime identifier |
        | `ApplicationName` | `SoftwareName` |
        | `ApplicationExecutableName` | `SoftwareExecutableFileNameWithoutExtension` |
        | `BuildVersion` | `SoftwareVersion` |
        | `OutputName` | The release asset name |
        | `Platform` | `x64` or `arm64` |
        | `Company` | `SoftwareCompany` |
        | `Copyright` | `SoftwareCopyright` |
        | `Description` | `SoftwareDescription` |
        | `Keywords` | `SoftwareKeywords` |
        | `RepositoryUrl` | `SoftwareRepositoryUrl` |
        | `ApplicationIcon` | `WindowsIconFile` |

        ## Before the first release

        1. Add this project to the solution so the pipeline discovers it.
        2. Replace `Resources/License.rtf` with the real license text.
        3. Replace the placeholder artwork in `Resources/`.
        4. Keep the generated `UpgradeCode` values stable; changing one makes Windows treat future
           installers as a different product instead of an upgrade.

        The installer lets users choose `INSTALLFOLDER` and records the selected directory, along with the current MSI
        product code, software version, architecture, and executable path, under the installer's registry key. An
        upgrade or repair restores the directory as the default unless the wizard or the command line supplies one.

        A full uninstall deletes that key outright and leaves nothing behind, so a later fresh install starts from the
        default directory rather than the one previously chosen.

        ## Installation scope

        `InstallerScope` defaults to `perMachineOrUser`, which lets the user pick the scope and starts on a non-elevated
        per-user installation. Set it to `perUser` or `perMachine` to enforce one scope and hide the selector. Windows
        Installer keeps a product in the context it was first installed in, so the selector is disabled while a previous
        installation is detected, and a silent installation is per-user unless `ALLUSERS=1` is passed:

        ```powershell
        msiexec /i <package>.msi ALLUSERS=1 /qn
        ```

        The shortcut and PATH choices of the previous installation are restored on silent and basic-UI installs too,
        which never run the wizard.

        ## PATH registration

        Set `InstallerPathRegistration` in this project or on the command line to configure PATH registration:

        | Value | Behavior |
        | --- | --- |
        | *(blank)* | Disable PATH registration and hide the option. |
        | `Register` | Always append the install directory to PATH and hide the option. |
        | `UserDefaultNo` | Show an unchecked option for the user. |
        | `UserDefaultYes` | Show a checked option for the user. |

        Per-user installations update the current user's PATH; per-machine installations update the system PATH. Which
        of the two applies follows the installation context Windows Installer resolved, not the scope picked in the
        wizard, because a per-user installation cannot write the system PATH. The selected option is restored on
        upgrades, and the install directory owned by this MSI is removed from PATH during uninstall without removing
        unrelated PATH entries. The entry is the installation directory as Windows Installer resolves it, so it carries
        a trailing separator.

        ## Context menu ("Open with")

        Set `ContextMenuOpenWithFileAssociations` in this project, on the command line, or through Fallout's
        `WindowsInstallerOptions.ContextMenuOpenWithFileAssociations` to register the application in the Windows Explorer right-click
        context menu for specified file types or extensions:

        ```xml
        <ContextMenuOpenWithFileAssociations>.sl1;.sl1s;*.zip;*.photon</ContextMenuOpenWithFileAssociations>
        ```

        Leave it blank to omit context menu registration. Specify `*` to show the context menu for all files.

        ## Authenticode signing

        Set `AuthenticodeCertificateThumbprint` to the SHA-1 thumbprint of a code-signing certificate in the current
        user's certificate store. Every `.exe` and `.dll` in the payload is signed, which for a self-contained publish
        replaces the signatures the .NET runtime binaries ship with. Redefine the `InstallerPayloadToSign` item to
        narrow that set, for example to `$(PublishDirectory)\$(ApplicationExecutableName).exe` for the entry executable
        alone. Each file costs one timestamped `signtool` invocation, so a self-contained payload of a few hundred
        assemblies adds several minutes to a signed release build.

        ## Installer artwork

        | Property | Image size | Layout |
        | --- | --- | --- |
        | `InstallerDialogImage` | 493 × 312 pixels | Welcome and completion background. Place artwork in the leftmost 164 pixels; keep the right side clear for wizard text. |
        | `InstallerBannerImage` | 493 × 58 pixels | Header on subsequent pages, including installation options. Place the logo at the right edge and keep the left side clear for titles. |

        Use BMP or PNG images. Each property is optional; omitting it retains the corresponding WiX default,
        and a configured missing file fails the build.

        See the [WiX artwork documentation](https://docs.firegiant.com/wix/tools/wixext/wixui/#replacing-the-default-bitmaps).

        """;

    #endregion
}

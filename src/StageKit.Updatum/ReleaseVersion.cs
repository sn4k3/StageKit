namespace StageKit.Updatum;

internal sealed record ReleaseVersion(Version Number, string[] Prerelease) : IComparable<ReleaseVersion>
{
    internal static ReleaseVersion? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;

        var text = value.AsSpan();
        if (text[0] is 'v' or 'V') text = text[1..];
        var metadata = text.IndexOf('+');
        if (metadata >= 0) text = text[..metadata];

        // Keep accepting legacy underscore-suffixed tags.
        var suffix = text.IndexOfAny('-', '_');
        if (!Version.TryParse(suffix < 0 ? text : text[..suffix], out var number))
            return null;

        // Suffixes that are not valid SemVer are still accepted, so their releases are not hidden from users.
        return new ReleaseVersion(number, suffix < 0 ? [] : text[(suffix + 1)..].ToString().Split('.'));
    }

    /// <summary>
    /// Adds the prerelease suffix of the informational version to <paramref name="current"/> when both have the same number.
    /// </summary>
    internal static ReleaseVersion FromCurrent(Version current, string? informationalVersion)
    {
        var stable = new ReleaseVersion(current, []);
        var informational = Parse(informationalVersion);
        return informational is not null && stable.CompareTo(new ReleaseVersion(informational.Number, [])) == 0
            ? informational
            : stable;
    }

    public int CompareTo(ReleaseVersion? other)
    {
        if (other is null) return 1;

        var comparison = Normalize(Number).CompareTo(Normalize(other.Number));
        if (comparison != 0) return comparison;

        if (Prerelease.Length == 0) return other.Prerelease.Length == 0 ? 0 : 1;
        if (other.Prerelease.Length == 0) return -1;

        for (var i = 0; i < Math.Min(Prerelease.Length, other.Prerelease.Length); i++)
        {
            comparison = CompareIdentifier(Prerelease[i], other.Prerelease[i]);
            if (comparison != 0) return comparison;
        }

        return Prerelease.Length.CompareTo(other.Prerelease.Length);
    }

    private static Version Normalize(Version version) =>
        new(version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision));

    private static int CompareIdentifier(string left, string right)
    {
        var leftIsNumber = left.All(char.IsAsciiDigit);
        var rightIsNumber = right.All(char.IsAsciiDigit);
        if (leftIsNumber != rightIsNumber) return leftIsNumber ? -1 : 1;
        if (leftIsNumber)
        {
            left = left.TrimStart('0');
            right = right.TrimStart('0');
            var lengthComparison = left.Length.CompareTo(right.Length);
            if (lengthComparison != 0) return lengthComparison;
        }

        return string.CompareOrdinal(left, right);
    }
}

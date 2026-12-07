namespace BHS.CRG.Application.Updates;

public static class AndroidReleaseVersion
{
    public static int? VersionCode(string? productVersion)
    {
        if (!AppVersion.TryParse(productVersion, out var version)
            || productVersion != FormattableString.Invariant($"{version.Major}.{version.Minor}.{version.Patch}")
            || version.Minor >= 1_000 || version.Patch >= 1_000)
            return null;

        var code = version.Major * 1_000_000L + version.Minor * 1_000 + version.Patch;
        return code is >= 1 and <= 2_100_000_000 ? (int)code : null;
    }
}

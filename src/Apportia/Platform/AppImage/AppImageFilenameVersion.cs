using System.Text.RegularExpressions;

namespace Apportia.Platform.AppImage;

public static partial class AppImageFilenameVersion
{
    // boundary-anchored so a trailing digit in the app name isn't eaten as version
    [GeneratedRegex(@"(?:^|[-_.\s])v?(\d+(?:\.\d+){1,3})(?:[-_.\s]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex VersionRegex();

    public static string? TryExtract(string filenameWithoutExtension)
    {
        if (string.IsNullOrEmpty(filenameWithoutExtension))
            return null;
        var m = VersionRegex().Match(filenameWithoutExtension);
        return m.Success ? m.Groups[1].Value : null;
    }
}

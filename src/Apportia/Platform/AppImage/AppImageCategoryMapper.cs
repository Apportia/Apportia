using System.Text;

namespace Apportia.Platform.AppImage;

public static class AppImageCategoryMapper
{
    public static string? MapFirstMatching(IReadOnlyList<string> desktopCategories, IReadOnlyList<string> availableCategories)
    {
        if (desktopCategories.Count == 0 || availableCategories.Count == 0)
            return null;

        foreach (var cat in desktopCategories)
        {
            var match = availableCategories.FirstOrDefault(a => a.Equals(cat, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        // substring fallback so `AudioVideo` hits "Audio & Video"
        foreach (var cat in desktopCategories)
        {
            var match = availableCategories.FirstOrDefault(a =>
                                                               a.Contains(cat, StringComparison.OrdinalIgnoreCase) ||
                                                               cat.Contains(a, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                return match;
        }

        return null;
    }

    // normalizes + tolerates singular/plural so `ImageEditor` matches "Image Editors"
    public static string? MapSubCategory(
        string? genericName,
        IReadOnlyList<string> desktopCategories,
        IReadOnlyList<string> availableSubCategories)
    {
        if (availableSubCategories.Count == 0)
            return null;

        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(genericName))
            candidates.Add(genericName);
        candidates.AddRange(desktopCategories);

        foreach (var cand in candidates)
        {
            var candN = Normalize(cand);
            if (candN.Length == 0)
                continue;
            var match = availableSubCategories.FirstOrDefault(a => PluralEquals(Normalize(a), candN));
            if (match is not null)
                return match;
        }

        return null;
    }

    private static bool PluralEquals(string a, string b)
    {
        if (a.Equals(b, StringComparison.Ordinal))
            return true;
        if (a.Length == b.Length + 1 && a.EndsWith('s') && a[..^1].Equals(b, StringComparison.Ordinal))
            return true;
        return b.Length == a.Length + 1 && b.EndsWith('s') && b[..^1].Equals(a, StringComparison.Ordinal);
    }

    private static string Normalize(string s)
    {
        if (string.IsNullOrEmpty(s))
            return string.Empty;
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Where(char.IsLetterOrDigit))
            sb.Append(char.ToLowerInvariant(ch));
        return sb.ToString();
    }
}

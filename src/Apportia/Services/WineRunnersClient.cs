using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Apportia.Text;

namespace Apportia.Services;

public sealed record WineRunnerRelease(string Version, string Variant, string ArchiveName, string DownloadUrl);

internal sealed class WineReleasesCache
{
    public DateTime FetchedAt { get; set; }
    public List<WineRunnerRelease> Releases { get; set; } = [];
}

/// Fetches Kron4ek/Wine-Builds releases across branches (vanilla / staging / staging-tkg) and
/// architectures (amd64 / amd64-wow64 / x86). Each (version, variant) pair becomes one release.
/// Cached to disk for 6h; falls back to stale cache when the GitHub API is unreachable or rate-limited.
public static partial class WineRunnersClient
{
    public const string DefaultVariant = "default";

    // PortableApps launchers crash on startup under Wine 11+ (even wow64), so 10.20
    // stays pinned and preselected even once it falls off the GitHub window.
    public const string RecommendedVersion = "10.20";

    private const string Repo = "Kron4ek/Wine-Builds";

    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(6);

    private static readonly string CacheFile =
        Path.Combine(AppContext.BaseDirectory, "Data", "wine_releases.json");

    // Ordered from "recommended" to "niche"; used to sort the variant dropdown and to pick a
    // sensible fallback when the user's preferred variant isn't available for a given version.
    private static readonly string[] VariantOrder =
    [
        "default", "amd64", "x86",
        "staging", "staging-amd64", "staging-x86",
        "staging-tkg", "staging-tkg-amd64", "staging-tkg-x86"
    ];

    public static async Task<IReadOnlyList<WineRunnerRelease>> FetchReleasesAsync(CancellationToken ct = default)
    {
        var cache = LoadCache();
        if (cache != null && DateTime.UtcNow - cache.FetchedAt < CacheTtl)
            return cache.Releases;

        var releases = await GitHubClient.FetchReleasesAsync(Repo, 100, ct);
        if (releases.Count == 0)
            return cache?.Releases ?? [];

        var mapped = releases
                     .SelectMany(r => r.Assets.Count > 0 ? r.Assets : SynthesizeAssets(r.TagName))
                     .Concat(SynthesizeAssets(RecommendedVersion))
                     .Select(a => (Asset: a, Match: AssetNameRegex().Match(a.Name)))
                     .Where(x => x.Match.Success)
                     .Select(x =>
                     {
                         var branch = x.Match.Groups["branch"].Success ? x.Match.Groups["branch"].Value : null;
                         var arch = x.Match.Groups["arch"].Value;
                         var variant = BuildVariant(branch, arch);
                         var version = x.Match.Groups["ver"].Value;
                         return new WineRunnerRelease(version, variant, x.Asset.Name, x.Asset.DownloadUrl);
                     })
                     .GroupBy(r => (r.Version, r.Variant))
                     .Select(g => g.First())
                     .OrderByDescending(r => ParseVersion(r.Version))
                     .ThenBy(r => VariantRank(r.Variant))
                     .ToList();

        if (mapped.Count == 0)
            return cache?.Releases ?? [];

        SaveCache(new WineReleasesCache { FetchedAt = DateTime.UtcNow, Releases = mapped });
        return mapped;
    }

    private static string BuildVariant(string? branch, string arch)
    {
        // amd64-wow64 is the recommended arch (64 + 32-bit via WoW64) so it owns the bare
        // branch name ("default", "staging", ...); pure amd64 and x86 get explicit suffixes.
        var archSuffix = arch switch
        {
            "amd64" => "amd64",
            "x86" => "x86",
            _ => string.Empty
        };
        if (branch is null)
            return string.IsNullOrEmpty(archSuffix) ? "default" : archSuffix;
        return string.IsNullOrEmpty(archSuffix) ? branch : $"{branch}-{archSuffix}";
    }

    private static int VariantRank(string variant)
    {
        var idx = Array.IndexOf(VariantOrder, variant);
        return idx >= 0 ? idx : VariantOrder.Length;
    }

    public static string VariantLabel(string variant)
    {
        return variant switch
        {
            "default" => "64 + 32-bit (recommended)",
            "amd64" => "64-bit",
            "x86" => "32-bit",
            "staging" => "Staging (64 + 32-bit)",
            "staging-amd64" => "Staging (64-bit)",
            "staging-x86" => "Staging (32-bit)",
            "staging-tkg" => "Staging + Gaming patches (64 + 32-bit)",
            "staging-tkg-amd64" => "Staging + Gaming patches (64-bit)",
            "staging-tkg-x86" => "Staging + Gaming patches (32-bit)",
            _ => variant
        };
    }

    /// Atom fallback yields tags without asset lists — reconstruct the known Kron4ek asset URLs
    /// by convention so a release still appears across all variants.
    private static IEnumerable<GhAsset> SynthesizeAssets(string tag)
    {
        string[] suffixes =
        [
            "-amd64.tar.xz", "-amd64-wow64.tar.xz", "-x86.tar.xz",
            "-staging-amd64.tar.xz", "-staging-amd64-wow64.tar.xz", "-staging-x86.tar.xz",
            "-staging-tkg-amd64.tar.xz", "-staging-tkg-amd64-wow64.tar.xz", "-staging-tkg-x86.tar.xz"
        ];
        foreach (var suffix in suffixes)
        {
            var name = $"wine-{tag}{suffix}";
            yield return new GhAsset
            {
                Name = name,
                DownloadUrl = $"https://github.com/{Repo}/releases/download/{tag}/{name}"
            };
        }
    }

    private static WineReleasesCache? LoadCache()
    {
        try
        {
            if (!File.Exists(CacheFile))
                return null;
            var text = File.ReadAllText(CacheFile);
            var cache = JsonSerializer.Deserialize(text, WineReleasesJsonContext.Default.WineReleasesCache);
            if (cache is null)
                return null;
            // Drop entries whose variant key doesn't match the current naming scheme — avoids
            // showing raw keys like "wow64" in the dropdown after a key-rename.
            cache.Releases = cache.Releases.Where(r => Array.IndexOf(VariantOrder, r.Variant) >= 0).ToList();
            return cache;
        }
        catch
        {
            return null;
        }
    }

    private static void SaveCache(WineReleasesCache cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile)!);
            File.WriteAllText(CacheFile,
                              JsonSerializer.Serialize(cache, WineReleasesJsonContext.Default.WineReleasesCache));
        }
        catch
        {
            /* best-effort */
        }
    }

    /// Resolves the release named by (version, variant). When version is "latest" the newest
    /// version is substituted. When the requested variant isn't available for the chosen version
    /// falls back to the next entry in VariantOrder that exists for that version.
    public static WineRunnerRelease? PickRelease(IReadOnlyList<WineRunnerRelease> releases, string version, string variant)
    {
        if (releases.Count == 0)
            return null;
        var resolvedVersion = version.Equals("latest", StringComparison.OrdinalIgnoreCase)
            ? releases.OrderByDescending(r => ParseVersion(r.Version)).First().Version
            : version;
        var forVersion = releases.Where(r => r.Version.Equals(resolvedVersion, StringComparison.OrdinalIgnoreCase)).ToList();
        if (forVersion.Count == 0)
            return null;
        var exact = forVersion.FirstOrDefault(r => r.Variant.Equals(variant, StringComparison.OrdinalIgnoreCase));
        return exact ?? forVersion.OrderBy(r => VariantRank(r.Variant)).First();
    }

    /// Returns the variants available for `version` (or the newest version when `version` is "latest"),
    /// sorted by the canonical VariantOrder.
    public static IReadOnlyList<string> VariantsFor(IReadOnlyList<WineRunnerRelease> releases, string version)
    {
        if (releases.Count == 0)
            return [];
        var resolvedVersion = version.Equals("latest", StringComparison.OrdinalIgnoreCase)
            ? releases.OrderByDescending(r => ParseVersion(r.Version)).First().Version
            : version;
        return
        [
            .. releases
               .Where(r => r.Version.Equals(resolvedVersion, StringComparison.OrdinalIgnoreCase))
               .Select(r => r.Variant)
               .Distinct()
               .OrderBy(VariantRank)
        ];
    }

    /// Distinct version strings newest-first. To keep the dropdown usable we show the top 5
    /// entries of the newest major plus the newest entry of every older major — otherwise the
    /// current major (dozens of point releases) buries older ones like v10 that users may want.
    public static IReadOnlyList<string> Versions(IReadOnlyList<WineRunnerRelease> releases)
    {
        var distinct = releases
                       .Select(r => r.Version)
                       .Distinct()
                       .OrderByDescending(ParseVersion)
                       .ToList();
        if (distinct.Count == 0)
            return distinct;

        var byMajor = distinct
                      .GroupBy(v => ParseVersion(v).Major)
                      .OrderByDescending(g => g.Key)
                      .ToList();

        List<string> result =
        [
            .. byMajor[0].Take(5),
            .. byMajor.Skip(1).Select(group => group.First())
        ];
        if (!result.Contains(RecommendedVersion) && distinct.Contains(RecommendedVersion))
            result.Add(RecommendedVersion);
        return result;
    }

    /// True when Bundled+"latest" is configured, a runner is installed, and the newest available
    /// release for the configured variant doesn't match the installed one. Returns false on any
    /// missing precondition or fetch failure so background callers can silently skip signalling.
    public static async Task<bool> HasLatestUpdateAsync(CancellationToken ct = default)
    {
        var settings = SettingsService.Load();
        if (!settings.WineMode.Equals("Bundled", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!settings.WineVersion.Equals("latest", StringComparison.OrdinalIgnoreCase))
            return false;
        var installed = WineService.ResolveActiveRunnerDir();
        if (installed is null)
            return false;
        var releases = await FetchReleasesAsync(ct);
        var latest = PickRelease(releases, "latest", settings.WineVariant);
        if (latest is null)
            return false;
        var installedName = Path.GetFileName(installed.TrimEnd(Path.DirectorySeparatorChar));
        var latestName = StripExtension(latest.ArchiveName);
        return !installedName.Equals(latestName, StringComparison.OrdinalIgnoreCase);
    }

    /// Downloads the tarball to a temp file, then extracts into Data/Linux/runners/&lt;basename&gt;/.
    /// Removes older sibling runner directories on success. Returns the runner path or null on failure.
    public static async Task<string?> DownloadAndInstallAsync(
        WineRunnerRelease release,
        IProgress<double>? progress = null,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(WineService.RunnersDir);
        var basename = StripExtension(release.ArchiveName);
        var targetDir = Path.Combine(WineService.RunnersDir, basename);
        if (Directory.Exists(targetDir) && Directory.EnumerateFileSystemEntries(targetDir).Any())
        {
            CleanupOldRunners(basename);
            return targetDir;
        }

        var tempArchive = Path.Combine(WineService.RunnersDir, release.ArchiveName + ".tmp");
        try
        {
            await DownloadWithProgressAsync(release.DownloadUrl, tempArchive, progress, ct);

            Directory.CreateDirectory(targetDir);
            var ok = await ExtractTarballAsync(tempArchive, targetDir, ct);
            if (!ok)
            {
                TryDeleteDir(targetDir);
                return null;
            }

            FlattenSingleTopLevel(targetDir);
            CleanupOldRunners(basename);
            return targetDir;
        }
        catch (Exception ex)
        {
            Log.Write(string.Format(LogText.Wine.RunnerDownloadFailedFormat, ex.Message));
            TryDeleteDir(targetDir);
            return null;
        }
        finally
        {
            TryDeleteFile(tempArchive);
        }
    }

    private static async Task DownloadWithProgressAsync(
        string url,
        string dest,
        IProgress<double>? progress,
        CancellationToken ct)
    {
        if (!await GitHubClient.DownloadAssetAsync(url, dest, progress, ct))
            throw new IOException(string.Format(LogText.Install.DownloadUrlFailedFormat, url));
    }

    private static async Task<bool> ExtractTarballAsync(string archive, string destDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("tar")
        {
            ArgumentList = { "-xf", archive, "-C", destDir },
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true
        };
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null)
                return false;
            await proc.WaitForExitAsync(ct);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    /// Kron4ek tarballs contain one top-level directory like "wine-10.0-amd64/". Move its contents up.
    private static void FlattenSingleTopLevel(string dir)
    {
        var entries = Directory.GetFileSystemEntries(dir);
        if (entries.Length != 1 || !Directory.Exists(entries[0]))
            return;
        var inner = entries[0];
        foreach (var child in Directory.GetFileSystemEntries(inner))
        {
            var target = Path.Combine(dir, Path.GetFileName(child));
            if (Directory.Exists(child))
                Directory.Move(child, target);
            else
                File.Move(child, target);
        }

        Directory.Delete(inner);
    }

    private static void CleanupOldRunners(string keep)
    {
        try
        {
            foreach (var d in Directory.EnumerateDirectories(WineService.RunnersDir))
            {
                if (Path.GetFileName(d).Equals(keep, StringComparison.Ordinal))
                    continue;
                TryDeleteDir(d);
            }
        }
        catch
        {
            /* best-effort */
        }
    }

    private static void TryDeleteDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, true);
        }
        catch
        {
            /* leftover; harmless */
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            /* leftover; harmless */
        }
    }

    public static string StripExtension(string name)
    {
        if (name.EndsWith(".tar.xz", StringComparison.OrdinalIgnoreCase))
            return name[..^".tar.xz".Length];
        return name.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)
            ? name[..^".tar.gz".Length]
            : Path.GetFileNameWithoutExtension(name);
    }

    private static Version ParseVersion(string s)
    {
        var core = s.Split('-')[0];
        return Version.TryParse(core.Contains('.') ? core : core + ".0", out var v) ? v : new Version(0, 0);
    }

    // Matches wine-X.Y[.Z][-rc*][-staging[-tkg]]-(amd64[-wow64]|x86).tar.xz
    [GeneratedRegex(
        @"^wine-(?<ver>\d+(\.\d+){1,3}(-rc\d+)?)(?:-(?<branch>staging(?:-tkg)?))?-(?<arch>amd64(?:-wow64)?|x86)\.tar\.xz$",
        RegexOptions.IgnoreCase)]
    private static partial Regex AssetNameRegex();
}

[JsonSerializable(typeof(WineReleasesCache))]
[JsonSerializable(typeof(WineRunnerRelease))]
internal partial class WineReleasesJsonContext : JsonSerializerContext;

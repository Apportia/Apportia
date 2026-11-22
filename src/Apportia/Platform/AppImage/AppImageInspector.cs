using System.Diagnostics;
using Apportia.Services;

namespace Apportia.Platform.AppImage;

// Linux uses --appimage-extract, Windows falls back to a bundled 7z on the squashfs tail.
// Caller owns the returned icon path and must delete it.
public static class AppImageInspector
{
    public static async Task<AppImageMetadata?> InspectAsync(string appImagePath, CancellationToken ct = default)
    {
        using var ctx = await UnpackAsync(appImagePath, ct);
        if (ctx is null)
            return null;

        var fields = TryReadDesktop(ctx);
        var icon = TryCopyIconToTemp(ctx);

        var categories = fields.TryGetValue("Categories", out var catRaw)
            ? catRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : [];

        var website = fields.TryGetValue("X-AppImage-URL", out var url1) ? url1
            : fields.TryGetValue("Url", out var url2) ? url2
            : string.Empty;

        return new AppImageMetadata(
            fields.GetValueOrDefault("Name", string.Empty),
            fields.GetValueOrDefault("GenericName", string.Empty),
            fields.GetValueOrDefault("Comment", string.Empty),
            website,
            categories,
            icon);
    }

    private static Dictionary<string, string> TryReadDesktop(AppImageExtractionContext ctx)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var desktop = Directory
                          .EnumerateFiles(ctx.ExtractedRoot, "*.desktop", SearchOption.TopDirectoryOnly)
                          .FirstOrDefault();
            if (desktop is null)
                return result;

            var inEntry = false;
            foreach (var raw in File.ReadLines(desktop))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#'))
                    continue;
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    inEntry = line.Equals("[Desktop Entry]", StringComparison.Ordinal);
                    continue;
                }

                if (!inEntry)
                    continue;
                var eq = line.IndexOf('=');
                if (eq <= 0)
                    continue;
                var key = line[..eq].Trim();
                if (key.Contains('['))
                    continue;
                result.TryAdd(key, line[(eq + 1)..].Trim());
            }
        }
        catch
        {
            // malformed .desktop; keep partial parse
        }

        return result;
    }

    private static string? TryCopyIconToTemp(AppImageExtractionContext ctx)
    {
        var icon = FindIcon(ctx.ExtractedRoot);
        if (icon is null)
            return null;

        var destPath = Path.Combine(Path.GetTempPath(), "apportia-appimage-icon-" + Guid.NewGuid().ToString("N")[..12] + ".png");
        try
        {
            File.Copy(icon, destPath, true);
            return destPath;
        }
        catch
        {
            return null;
        }
    }

    private static string? FindIcon(string root)
    {
        var dirIcon = Path.Combine(root, ".DirIcon");
        if (File.Exists(dirIcon) && IsPngLike(dirIcon))
            return dirIcon;

        var rootPng = Directory
                      .EnumerateFiles(root, "*.png", SearchOption.TopDirectoryOnly)
                      .FirstOrDefault();
        if (rootPng is not null)
            return rootPng;

        var iconsDir = Path.Combine(root, "usr", "share", "icons");
        if (!Directory.Exists(iconsDir))
            return null;

        return Directory
               .EnumerateFiles(iconsDir, "*.png", SearchOption.AllDirectories)
               .OrderByDescending(p => new FileInfo(p).Length)
               .FirstOrDefault();
    }

    private static bool IsPngLike(string path)
    {
        try
        {
            Span<byte> header = stackalloc byte[4];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return fs.Read(header) == 4 && header[0] == 0x89 && header[1] == 'P' && header[2] == 'N' && header[3] == 'G';
        }
        catch
        {
            return false;
        }
    }

    private static async Task<AppImageExtractionContext?> UnpackAsync(string appImagePath, CancellationToken ct)
    {
        if (!File.Exists(appImagePath))
            return null;

        var tempDir = Path.Combine(Path.GetTempPath(), "apportia-appimage-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(tempDir);

        if (OperatingSystem.IsLinux())
        {
            EnsureExecutable(appImagePath);
            return await UnpackViaAppImageExtractAsync(appImagePath, tempDir, ct);
        }

        return await UnpackViaSevenZipAsync(appImagePath, tempDir, ct);
    }

    private static async Task<AppImageExtractionContext?> UnpackViaAppImageExtractAsync(
        string appImagePath, string tempDir, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(appImagePath)
        {
            Arguments = "--appimage-extract",
            WorkingDirectory = tempDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (!await RunAsync(psi, ct))
        {
            TryDelete(tempDir);
            return null;
        }

        var root = Path.Combine(tempDir, "squashfs-root");
        if (!Directory.Exists(root))
        {
            TryDelete(tempDir);
            return null;
        }

        return new AppImageExtractionContext(appImagePath, root, tempDir);
    }

    private static async Task<AppImageExtractionContext?> UnpackViaSevenZipAsync(
        string appImagePath, string tempDir, CancellationToken ct)
    {
        var sevenZip = AppDeployService.FindSevenZip(AppDeployService.AppsDir);
        if (sevenZip is null)
        {
            TryDelete(tempDir);
            return null;
        }

        var psi = new ProcessStartInfo(sevenZip)
        {
            Arguments = $"x -y -o\"{tempDir}\" \"{appImagePath}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        if (!await RunAsync(psi, ct))
        {
            TryDelete(tempDir);
            return null;
        }

        // 7z dumps the tree flat into tempDir, so root == tempDir
        return new AppImageExtractionContext(appImagePath, tempDir, tempDir);
    }

    private static async Task<bool> RunAsync(ProcessStartInfo psi, CancellationToken ct)
    {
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

    private static void EnsureExecutable(string path)
    {
        if (!OperatingSystem.IsLinux())
            return;
        try
        {
            var mode = File.GetUnixFileMode(path);
            const UnixFileMode execBits = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
            if ((mode & execBits) != execBits)
                File.SetUnixFileMode(path, mode | execBits);
        }
        catch
        {
            // --appimage-extract will fail loudly if chmod didn't take
        }
    }

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, true);
        }
        catch
        {
            // best-effort
        }
    }
}
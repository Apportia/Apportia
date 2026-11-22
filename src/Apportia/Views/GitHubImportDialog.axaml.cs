using System.Globalization;
using System.IO.Compression;
using Apportia.Platform;
using Apportia.Platform.AppImage;
using Apportia.Services;
using Apportia.Text;
using Apportia.Ui;
using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Apportia.Views;

public partial class GitHubImportDialog : Window
{
    private static readonly string[] ExcludedKeywords =
        ["arm64", "aarch64", "riscv64", "macos", "osx", "darwin"];

    private static readonly string[] Arch64Keywords =
        ["amd64", "x64", "64bit", "64-bit"];

    private static readonly string[] Arch32Keywords =
        ["x86", "32bit", "32-bit"];

    private readonly Func<string, string, string, string, string, Task<bool>>? _confirmHashMismatch;
    private List<GhAsset> _assets = [];
    private GhRelease? _release;
    private double _releaseAgeYears;
    private bool _suppressSplit;

    public GitHubImportDialog()
    {
        InitializeComponent();
        WindowAutoRecenter.Attach(this);
    }

    public GitHubImportDialog(Func<string, string, string, string, string, Task<bool>> confirmHashMismatch) : this()
    {
        _confirmHashMismatch = confirmHashMismatch;
    }

    public bool Success { get; private set; }
    public string ExtractedFolder { get; private set; } = string.Empty;
    public string Version { get; private set; } = string.Empty;
    public string DisplayVersion { get; private set; } = string.Empty;
    public string UpdateDate { get; private set; } = string.Empty;
    public string DownloadPath { get; private set; } = string.Empty;
    public string DownloadFile { get; private set; } = string.Empty;
    public string DownloadPathCompanion { get; private set; } = string.Empty;
    public string DownloadFileCompanion { get; private set; } = string.Empty;
    public DateTime? DownloadFileMtime { get; private set; }
    public bool UpdateEnabled { get; private set; } = true;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Win32Window.ApplyDarkTitlebar(this);
    }

    private async void OnFetch(object? sender, RoutedEventArgs e)
    {
        try
        {
            var owner = OwnerBox.Text?.Trim() ?? string.Empty;
            var repo = RepoBox.Text?.Trim() ?? string.Empty;
            if (owner.Length == 0)
            {
                ShowError(UiText.Dialog.GitHubImportEnterOwner);
                return;
            }

            if (repo.Length == 0)
            {
                ShowError(UiText.Dialog.GitHubImportEnterRepo);
                return;
            }

            HideError();
            ReleasePanel.IsVisible = false;
            DownloadButton.IsVisible = false;
            ShowStatus(UiText.Dialog.GitHubImportFetching);
            FetchButton.IsEnabled = false;

            var (release, error) = await FetchWithRetriesAsync($"{owner}/{repo}");

            HideStatus();
            FetchButton.IsEnabled = true;

            if (release is null)
            {
                ShowError(error is { Length: > 0 } ? error : UiText.Dialog.GitHubImportFetchFailed);
                return;
            }

            if (release.TagName.Length == 0)
            {
                ShowError(UiText.Dialog.GitHubImportNoRelease);
                return;
            }

            _release = release;
            _assets = release.Assets.ToList();

            TagBox.Text = release.TagName;
            NameBox.Text = string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name;
            PublishedBox.Text = release.PublishedAt is { } dt
                ? RelativeDate.Format(dt.LocalDateTime)
                : string.Empty;

            _releaseAgeYears = release.PublishedAt is { } pub
                ? (DateTime.UtcNow - pub.UtcDateTime).TotalDays / 365.0
                : 0.0;
            AutoUpdateCheck.IsChecked = _releaseAgeYears < 1.0;
            AutoUpdateWarning.IsVisible = AutoUpdateCheck.IsChecked == true && _releaseAgeYears >= 2.0;

            var sevenZipAvailable = AppDeployService.FindSevenZip(AppDeployService.AppsDir) != null;
            _assets = _assets
                      .Where(a => IsSupportedAsset(a.Name, sevenZipAvailable))
                      .OrderBy(a => AssetSortKey(a.Name))
                      .ToList();

            AssetCombo.ItemsSource = _assets.Select(a => a.Name).ToList();
            AssetCombo.SelectedIndex = _assets.Count > 0 ? 0 : -1;
            RefreshCompanionAssetCombo();

            ReleasePanel.IsVisible = true;
            DownloadButton.IsVisible = _assets.Count > 0;
            if (_assets.Count == 0)
                ShowError(UiText.Dialog.GitHubImportNoSupportedAssets);
        }
        catch (Exception ex)
        {
            FetchButton.IsEnabled = true;
            HideStatus();
            ShowError(ex.Message);
        }
    }

    private async void OnDownload(object? sender, RoutedEventArgs e)
    {
        try
        {
            if (_release is null || AssetCombo.SelectedIndex < 0 || AssetCombo.SelectedIndex >= _assets.Count)
                return;

            var asset = _assets[AssetCombo.SelectedIndex];
            var companion = SelectedCompanionAsset();
            if (companion is not null)
            {
                await DownloadPairedAsync(asset, companion);
                return;
            }

            var isPaf = asset.Name.EndsWith(".paf.exe", StringComparison.OrdinalIgnoreCase);
            var isAppImage = !isPaf && asset.Name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase);
            var isSevenZip = !isPaf && !isAppImage && asset.Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);
            var isZip = !isPaf && !isAppImage && asset.Name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
            if (!isZip && !isSevenZip && !isPaf && !isAppImage)
            {
                ShowError(UiText.Dialog.GitHubImportUnsupportedAsset);
                return;
            }

            var sevenZipPath = isSevenZip ? AppDeployService.FindSevenZip(AppDeployService.AppsDir) : null;
            if (isSevenZip && sevenZipPath == null)
            {
                ShowError(UiText.Dialog.GitHubImportSevenZipMissing);
                return;
            }

            var repo = RepoBox.Text?.Trim() ?? string.Empty;
            var extension = isPaf ? ".paf.exe"
                : isAppImage ? ".AppImage"
                : isSevenZip ? ".7z"
                : ".zip";
            var tempZip = Path.Combine(Path.GetTempPath(), $"apportia_gh_{Guid.NewGuid():N}{extension}");

            try
            {
                HideError();
                DownloadButton.IsEnabled = false;
                FetchButton.IsEnabled = false;
                ShowStatus(string.Format(UiText.Dialog.GitHubImportDownloadingFormat, asset.Name));

                var ok = await GitHubClient.DownloadAssetAsync(asset.DownloadUrl, tempZip);
                if (!ok)
                {
                    ShowError(UiText.Dialog.GitHubImportDownloadFailed);
                    DownloadButton.IsEnabled = true;
                    FetchButton.IsEnabled = true;
                    HideStatus();
                    return;
                }

                var sha256 = asset.Sha256Hex;
                if (sha256.Length > 0 && AppDeployService.VerifyHash(tempZip, sha256) == HashResult.Invalid)
                {
                    var proceed = _confirmHashMismatch != null &&
                                  await _confirmHashMismatch(repo, repo, asset.Name, sha256, tempZip);
                    if (!proceed)
                    {
                        ShowError(UiText.Dialog.InstallHashMismatchBody);
                        DownloadButton.IsEnabled = true;
                        FetchButton.IsEnabled = true;
                        HideStatus();
                        return;
                    }
                }

                string folderName;
                string destDir;
                if (isPaf)
                {
                    ShowStatus(UiText.Dialog.GitHubImportInstalling);
                    var baseName = repo.Contains("Portable", StringComparison.OrdinalIgnoreCase) ? repo : repo + "Portable";
                    folderName = CustomAppService.ReserveUniqueFolderName(baseName);
                    destDir = Path.Combine(CustomAppService.CustomAppsDir, folderName);
                    CustomAppService.EnsurePlatformStub();
                    try
                    {
                        await AppDeployService.ExecuteAsync(tempZip, folderName, CustomAppService.CustomAppsDir, false);
                    }
                    catch (Exception ex)
                    {
                        if (Directory.Exists(destDir))
                        {
                            try
                            {
                                Directory.Delete(destDir, true);
                            }
                            catch
                            {
                                // best-effort cleanup
                            }
                        }

                        ShowError($"{UiText.Dialog.GitHubImportInstallFailed}\n\n{ex.Message}");
                        DownloadButton.IsEnabled = true;
                        FetchButton.IsEnabled = true;
                        HideStatus();
                        return;
                    }

                    if (!Directory.Exists(destDir))
                    {
                        // paf installers may produce a folder whose casing differs from what we reserved
                        // (e.g. wine + case-sensitive linux fs). Adopt the on-disk casing rather than renaming.
                        var match =
                            Directory.EnumerateDirectories(CustomAppService.CustomAppsDir)
                                     .FirstOrDefault(d => string.Equals(Path.GetFileName(d), folderName, StringComparison.OrdinalIgnoreCase));

                        if (match != null)
                            destDir = match;
                    }

                    if (!Directory.Exists(destDir))
                    {
                        ShowError(UiText.Dialog.GitHubImportInstallFailed);
                        DownloadButton.IsEnabled = true;
                        FetchButton.IsEnabled = true;
                        HideStatus();
                        return;
                    }
                }
                else if (isAppImage)
                {
                    ShowStatus(UiText.Dialog.GitHubImportInstalling);

                    var sectionBase = await DeriveAppImageSectionNameAsync(tempZip, repo);
                    folderName = CustomAppService.ReserveUniqueFolderName(sectionBase);
                    destDir = Path.Combine(CustomAppService.CustomAppsDir, folderName);
                    try
                    {
                        Directory.CreateDirectory(destDir);
                        var destFile = Path.Combine(destDir, folderName + ".AppImage");
                        File.Move(tempZip, destFile);
                        if (OperatingSystem.IsLinux())
                        {
                            try
                            {
                                var mode = File.GetUnixFileMode(destFile);
                                File.SetUnixFileMode(destFile,
                                                     mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                            }
                            catch
                            {
                                // launch will re-fail if chmod didn't take
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        if (Directory.Exists(destDir))
                        {
                            try
                            {
                                Directory.Delete(destDir, true);
                            }
                            catch
                            {
                                // best-effort cleanup
                            }
                        }

                        ShowError($"{UiText.Dialog.GitHubImportInstallFailed}\n\n{ex.Message}");
                        DownloadButton.IsEnabled = true;
                        FetchButton.IsEnabled = true;
                        HideStatus();
                        return;
                    }
                }
                else
                {
                    ShowStatus(UiText.Dialog.GitHubImportExtracting);

                    folderName = CustomAppService.ReserveUniqueFolderName(repo);
                    destDir = Path.Combine(CustomAppService.CustomAppsDir, folderName);
                    try
                    {
                        if (isSevenZip)
                            await AppDeployService.ExtractAsync(sevenZipPath!, tempZip, destDir);
                        else
                            await Task.Run(() => ZipFile.ExtractToDirectory(tempZip, destDir));
                    }
                    catch (Exception ex)
                    {
                        if (Directory.Exists(destDir))
                        {
                            try
                            {
                                Directory.Delete(destDir, true);
                            }
                            catch
                            {
                                // best-effort cleanup
                            }
                        }

                        ShowError($"{UiText.Dialog.GitHubImportExtractionFailed}\n\n{ex.Message}");
                        DownloadButton.IsEnabled = true;
                        FetchButton.IsEnabled = true;
                        HideStatus();
                        return;
                    }
                }

                ExtractedFolder = destDir;
                Version = GitHubVersion.Derive(_release.TagName, _release.PublishedAt);
                DisplayVersion = _release.TagName;
                var publishedLocal = _release.PublishedAt?.LocalDateTime ?? DateTime.Today;
                UpdateDate = publishedLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                DownloadPath = $"https://github.com/{OwnerBox.Text?.Trim()}/{repo}";
                DownloadFile = asset.Name;
                DownloadFileMtime = publishedLocal;
                UpdateEnabled = AutoUpdateCheck.IsChecked == true;
                Success = true;
                Close();
            }
            finally
            {
                try
                {
                    if (File.Exists(tempZip))
                        File.Delete(tempZip);
                }
                catch
                {
                    // best-effort cleanup
                }
            }
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            DownloadButton.IsEnabled = true;
            FetchButton.IsEnabled = true;
            HideStatus();
        }
    }

    // AppImage keeps its asset name — ImportAppAsync renames it after exe selection
    private async Task DownloadPairedAsync(GhAsset primary, GhAsset companion)
    {
        var repo = RepoBox.Text?.Trim() ?? string.Empty;
        var companionIsSevenZip = companion.Name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);
        var sevenZipPath = companionIsSevenZip ? AppDeployService.FindSevenZip(AppDeployService.AppsDir) : null;
        if (companionIsSevenZip && sevenZipPath == null)
        {
            ShowError(UiText.Dialog.GitHubImportSevenZipMissing);
            return;
        }

        var tempPrimary = Path.Combine(Path.GetTempPath(), $"apportia_gh_{Guid.NewGuid():N}.AppImage");
        var tempCompanion = Path.Combine(Path.GetTempPath(),
                                         $"apportia_gh_{Guid.NewGuid():N}{(companionIsSevenZip ? ".7z" : ".zip")}");

        string? destDir = null;
        var success = false;
        try
        {
            HideError();
            DownloadButton.IsEnabled = false;
            FetchButton.IsEnabled = false;
            ShowStatus(string.Format(UiText.Dialog.GitHubImportDownloadingFormat, $"{primary.Name} + {companion.Name}"));

            var dlPrimary = GitHubClient.DownloadAssetAsync(primary.DownloadUrl, tempPrimary);
            var dlCompanion = GitHubClient.DownloadAssetAsync(companion.DownloadUrl, tempCompanion);
            await Task.WhenAll(dlPrimary, dlCompanion);
            if (!dlPrimary.Result || !dlCompanion.Result)
            {
                ShowError(UiText.Dialog.GitHubImportDownloadFailed);
                return;
            }

            if (!await VerifyHashAsync(repo, primary, tempPrimary) ||
                !await VerifyHashAsync(repo, companion, tempCompanion))
            {
                ShowError(UiText.Dialog.InstallHashMismatchBody);
                return;
            }

            ShowStatus(UiText.Dialog.GitHubImportInstalling);

            var sectionBase = await DeriveAppImageSectionNameAsync(tempPrimary, repo);
            var folderName = CustomAppService.ReserveUniqueFolderName(sectionBase);
            destDir = Path.Combine(CustomAppService.CustomAppsDir, folderName);
            Directory.CreateDirectory(destDir);

            var primaryDest = Path.Combine(destDir, primary.Name);
            File.Move(tempPrimary, primaryDest);
            if (OperatingSystem.IsLinux())
            {
                try
                {
                    var mode = File.GetUnixFileMode(primaryDest);
                    File.SetUnixFileMode(primaryDest,
                                         mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                }
                catch
                {
                    // launch will re-fail if chmod didn't take
                }
            }

            ShowStatus(UiText.Dialog.GitHubImportExtracting);
            if (companionIsSevenZip)
                await AppDeployService.ExtractAsync(sevenZipPath!, tempCompanion, destDir);
            else
                await Task.Run(() => ZipFile.ExtractToDirectory(tempCompanion, destDir));

            ExtractedFolder = destDir;
            Version = GitHubVersion.Derive(_release!.TagName, _release.PublishedAt);
            DisplayVersion = _release.TagName;
            var publishedLocal = _release.PublishedAt?.LocalDateTime ?? DateTime.Today;
            UpdateDate = publishedLocal.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var baseUrl = $"https://github.com/{OwnerBox.Text?.Trim()}/{repo}";
            DownloadPath = baseUrl;
            DownloadFile = primary.Name;
            DownloadPathCompanion = baseUrl;
            DownloadFileCompanion = companion.Name;
            DownloadFileMtime = publishedLocal;
            UpdateEnabled = AutoUpdateCheck.IsChecked == true;
            Success = true;
            success = true;
            Close();
        }
        catch (Exception ex)
        {
            ShowError($"{UiText.Dialog.GitHubImportInstallFailed}\n\n{ex.Message}");
        }
        finally
        {
            if (!success && destDir is not null && Directory.Exists(destDir))
            {
                try
                {
                    Directory.Delete(destDir, true);
                }
                catch
                {
                    // best-effort cleanup
                }
            }

            foreach (var tmp in new[] { tempPrimary, tempCompanion })
            {
                try
                {
                    if (File.Exists(tmp))
                        File.Delete(tmp);
                }
                catch
                {
                    // best-effort cleanup
                }
            }

            if (!success)
            {
                DownloadButton.IsEnabled = true;
                FetchButton.IsEnabled = true;
                HideStatus();
            }
        }
    }

    private async Task<bool> VerifyHashAsync(string repo, GhAsset asset, string tempFile)
    {
        var sha256 = asset.Sha256Hex;
        if (sha256.Length == 0 || AppDeployService.VerifyHash(tempFile, sha256) != HashResult.Invalid)
            return true;
        if (_confirmHashMismatch is null)
            return false;
        return await _confirmHashMismatch(repo, repo, asset.Name, sha256, tempFile);
    }

    private static async Task<string> DeriveAppImageSectionNameAsync(string appImagePath, string repoFallback)
    {
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var metadata = await AppImageInspector.InspectAsync(appImagePath);
                if (metadata is not null)
                {
                    if (!string.IsNullOrEmpty(metadata.IconTempPath))
                    {
                        try
                        {
                            File.Delete(metadata.IconTempPath);
                        }
                        catch
                        {
                            // tmpfs sweeps the leftover on next boot
                        }
                    }

                    var sanitized = CustomAppService.SanitizeSectionName(metadata.Name);
                    if (sanitized.Length >= CustomAppService.MinSectionNameLength)
                        return sanitized;
                }
            }
            catch
            {
                // fall back to repo name
            }
        }

        var repoSanitized = CustomAppService.SanitizeSectionName(repoFallback);
        return repoSanitized.Length >= CustomAppService.MinSectionNameLength ? repoSanitized : repoFallback;
    }

    private void OnPrimaryAssetSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        RefreshCompanionAssetCombo();
    }

    private void RefreshCompanionAssetCombo()
    {
        if (CompanionAssetCombo is null || CompanionAssetLabel is null)
            return;

        var primaryIsAppImage = AssetCombo.SelectedIndex >= 0 &&
                                AssetCombo.SelectedIndex < _assets.Count &&
                                _assets[AssetCombo.SelectedIndex].Name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase);

        if (!primaryIsAppImage)
        {
            CompanionAssetCombo.ItemsSource = null;
            CompanionAssetCombo.SelectedIndex = -1;
            CompanionAssetCombo.IsVisible = false;
            CompanionAssetLabel.IsVisible = false;
            return;
        }

        var primaryIndex = AssetCombo.SelectedIndex;
        var candidates = _assets
                         .Where((a, i) => i != primaryIndex && IsCompanionCandidate(a.Name))
                         .Select(a => a.Name)
                         .ToList();

        if (candidates.Count == 0)
        {
            CompanionAssetCombo.ItemsSource = null;
            CompanionAssetCombo.SelectedIndex = -1;
            CompanionAssetCombo.IsVisible = false;
            CompanionAssetLabel.IsVisible = false;
            return;
        }

        candidates.Insert(0, string.Empty);
        CompanionAssetCombo.ItemsSource = candidates;
        CompanionAssetCombo.SelectedIndex = 0;
        CompanionAssetCombo.IsVisible = true;
        CompanionAssetLabel.IsVisible = true;
    }

    private GhAsset? SelectedCompanionAsset()
    {
        if (CompanionAssetCombo.SelectedIndex <= 0)
            return null;
        if (CompanionAssetCombo.SelectedItem is not string name || name.Length == 0)
            return null;
        return _assets.FirstOrDefault(a => a.Name == name);
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnOwnerRepoTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressSplit)
            return;
        if (sender is not TextBox tb)
            return;
        var raw = tb.Text ?? string.Empty;
        if (!NeedsSplit(raw))
            return;
        var segments = SplitSegments(raw).ToList();
        var owner = segments.Count > 0 ? segments[0] : string.Empty;
        var repo = segments.Count > 1 ? segments[1] : string.Empty;
        _suppressSplit = true;
        OwnerBox.Text = owner;
        RepoBox.Text = repo;
        _suppressSplit = false;
    }

    private static bool NeedsSplit(string s)
    {
        return s.Contains('/') || s.Contains('\\');
    }

    private void OnAutoUpdateCheckedChanged(object? sender, RoutedEventArgs e)
    {
        AutoUpdateWarning?.IsVisible = AutoUpdateCheck.IsChecked == true && _releaseAgeYears >= 2.0;
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }

    private void HideError()
    {
        ErrorText.IsVisible = false;
    }

    private void ShowStatus(string message)
    {
        StatusText.Text = message;
        StatusText.IsVisible = true;
    }

    private void HideStatus()
    {
        StatusText.IsVisible = false;
    }

    private async Task<(GhRelease? Release, string? Error)> FetchWithRetriesAsync(string repo)
    {
        const int maxAttempts = 3;
        (GhRelease? Release, string? Error) last = (null, null);
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            last = await GitHubClient.FetchLatestReleaseAsync(repo, allowAtomFallback: false);
            if (last.Release is not null && last.Release.Assets.Count > 0 || attempt == maxAttempts)
                return last;
            ShowStatus(string.Format(UiText.Dialog.GitHubImportRetryingFormat, attempt, maxAttempts));
            await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt));
            ShowStatus(UiText.Dialog.GitHubImportFetching);
        }

        return last;
    }

    private static string[] SplitSegments(string? input)
    {
        var trimmed = input?.Trim() ?? string.Empty;
        if (trimmed.Length == 0)
            return [];
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            uri.Host.EndsWith("github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool IsCompanionCandidate(string name)
    {
        if (name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
            return false;
        return name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
               name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSupportedAsset(string name, bool sevenZipAvailable)
    {
        if (ContainsAny(name, ExcludedKeywords))
            return false;
        if (name.EndsWith(".paf.exe", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase))
            return true;
        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return true;
        return sevenZipAvailable && name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);
    }

    private static (int Type, int Portable, int Arch) AssetSortKey(string name)
    {
        var isAppImage = name.EndsWith(".AppImage", StringComparison.OrdinalIgnoreCase);
        var isPaf = name.EndsWith(".paf.exe", StringComparison.OrdinalIgnoreCase);
        // on non-Linux, AppImage sinks to the bottom
        var type = (isPaf, isAppImage, OperatingSystem.IsLinux()) switch
        {
            (_, true, true) => 0,
            (true, _, _) => 0,
            (_, true, false) => 2,
            _ => 1
        };
        var portable = name.Contains("portable", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
        int arch;
        if (ContainsAny(name, Arch64Keywords))
            arch = 0;
        else if (name.Contains("x86_64", StringComparison.OrdinalIgnoreCase))
            arch = 1;
        else if (ContainsAny(name, Arch32Keywords))
            arch = 3;
        else
            arch = 2;
        return (type, portable, arch);
    }

    private static bool ContainsAny(string name, string[] needles)
    {
        return needles.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));
    }
}

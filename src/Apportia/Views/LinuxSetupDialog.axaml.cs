using Apportia.Platform;
using Apportia.Services;
using Apportia.Text;
using Apportia.Ui;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Styling;

namespace Apportia.Views;

public partial class LinuxSetupDialog : Window
{
    private const string LatestKey = "latest";
    private const long RequiredDiskGib = 2;
    private const long RequiredDiskGibBytes = RequiredDiskGib * 1024L * 1024L * 1024L;

    private const string SaveLabel = UiText.Button.Save;
    private const string UpdateLabel = UiText.Button.Update;

    private CancellationTokenSource? _downloadCts;
    private string _initialMode = string.Empty;
    private string _initialVariant = string.Empty;
    private string _initialVersion = string.Empty;
    private IReadOnlyList<WineRunnerRelease> _releases = [];
    private bool _releasesRequested;
    private bool _suppressVariantReload;
    private bool _updateAvailable;

    public LinuxSetupDialog()
    {
        InitializeComponent();
        WindowAutoRecenter.Attach(this);
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Win32Window.ApplyDarkTitlebar(this);

        var settings = SettingsService.Load();
        _initialMode = settings.WineMode;
        _initialVersion = settings.WineVersion;
        _initialVariant = settings.WineVariant;
        var systemAvailable = WineService.IsSystemWineAvailable();

        SystemWinePanel.IsVisible = systemAvailable;
        SystemWineMissingWarning.IsVisible = !systemAvailable;
        var bundled = settings.WineMode.Equals("Bundled", StringComparison.OrdinalIgnoreCase);
        if (systemAvailable)
        {
            SystemModeRadio.IsChecked = !bundled;
            BundledModeRadio.IsChecked = bundled;
        }
        else
        {
            BundledModeRadio.IsChecked = true;
        }

        InstallFontsPill.IsChecked = settings.WineInstallFonts;
        ApplyThemePill.IsChecked = settings.WineApplyTheme;

        UpdateVersionPanelVisibility();
        EnsureReleasesLoaded();
    }

    private void OnModeChanged(object? sender, RoutedEventArgs e)
    {
        UpdateVersionPanelVisibility();
        EnsureReleasesLoaded();
        RefreshSaveButtonLabel();
    }

    private void EnsureReleasesLoaded()
    {
        if (_releasesRequested || BundledModeRadio.IsChecked != true)
            return;
        _releasesRequested = true;
        _ = LoadReleasesAsync();
    }

    private void OnVersionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_suppressVariantReload)
            PopulateVariantCombo();
        RefreshSaveButtonLabel();
    }

    private void OnVariantChanged(object? sender, SelectionChangedEventArgs e)
    {
        RefreshSaveButtonLabel();
    }

    private void RefreshSaveButtonLabel()
    {
        var showUpdate = IsInitialConfigUnchanged() && _updateAvailable;
        SaveButton.Content = showUpdate ? UpdateLabel : SaveLabel;
        SaveButton.Classes.Set("update", showUpdate);
    }

    private bool IsInitialConfigUnchanged()
    {
        var settings = SettingsService.Load();
        if (!settings.LinuxSetupCompleted)
            return false;
        if (BundledModeRadio.IsChecked != true)
            return false;
        if (!_initialMode.Equals("Bundled", StringComparison.OrdinalIgnoreCase))
            return false;
        var picked = SelectedVersion();
        if (picked is null || !picked.Equals(_initialVersion, StringComparison.OrdinalIgnoreCase))
            return false;
        var variant = SelectedVariant();
        return variant is not null && variant.Equals(_initialVariant, StringComparison.OrdinalIgnoreCase);
    }

    private string? SelectedVariant()
    {
        return (VariantCombo.SelectedItem as VariantItem)?.Key;
    }

    private void CheckForUpdate()
    {
        _updateAvailable = false;
        if (!_initialVersion.Equals(LatestKey, StringComparison.OrdinalIgnoreCase))
            return;
        if (!_initialMode.Equals("Bundled", StringComparison.OrdinalIgnoreCase))
            return;
        var latest = WineRunnersClient.PickRelease(_releases, LatestKey, _initialVariant);
        if (latest is null)
            return;
        var installed = WineService.ResolveActiveRunnerDir();
        if (installed is null)
            return;
        var installedName = Path.GetFileName(installed.TrimEnd(Path.DirectorySeparatorChar));
        var latestName = WineRunnersClient.StripExtension(latest.ArchiveName);
        _updateAvailable = !installedName.Equals(latestName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool FontsInstalled()
    {
        return Directory.Exists(WineService.FontsDir) &&
               Directory.EnumerateFiles(WineService.FontsDir).Any();
    }

    private void UpdateVersionPanelVisibility()
    {
        var showBundled = BundledModeRadio.IsChecked == true;
        VersionPanel.IsVisible = showBundled;
    }

    private async Task LoadReleasesAsync()
    {
        ErrorText.IsVisible = false;
        RetryButton.IsVisible = false;
        VersionHint.Text = UiText.Dialog.LinuxFetchingReleases;
        try
        {
            var releases = await WineRunnersClient.FetchReleasesAsync();
            _releases = releases;
            PopulateVersionCombo();
        }
        catch (Exception ex)
        {
            Log.Write(string.Format(LogText.Wine.ReleasesFetchFailedFormat, ex.Message));
            VersionHint.Text = string.Empty;
            ErrorText.Text = string.Format(UiText.Dialog.LinuxReleasesFetchFailedFormat, ex.Message);
            ErrorText.IsVisible = true;
            RetryButton.IsVisible = true;
        }
    }

    private void PopulateVersionCombo()
    {
        List<string> versions =
        [
            LatestKey,
            .. WineRunnersClient.Versions(_releases)
        ];
        var items = versions.Select(v => new VersionItem(v, FormatVersionLabel(v))).ToList();
        _suppressVariantReload = true;
        VersionCombo.ItemsSource = items;

        var settings = SettingsService.Load();
        var idx = items.FindIndex(v => v.Key.Equals(settings.WineVersion, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            idx = items.FindIndex(v => v.Key.Equals(WineRunnersClient.RecommendedVersion, StringComparison.OrdinalIgnoreCase));
        VersionCombo.SelectedIndex = idx >= 0 ? idx : 0;
        _suppressVariantReload = false;
        VersionHint.Text = UiText.Dialog.LinuxLatestHint;
        PopulateVariantCombo();
        CheckForUpdate();
        RefreshSaveButtonLabel();
    }

    private static string FormatVersionLabel(string version)
    {
        return version.Equals(WineRunnersClient.RecommendedVersion, StringComparison.OrdinalIgnoreCase)
            ? $"{version} (recommended)"
            : version;
    }

    private string? SelectedVersion()
    {
        return (VersionCombo.SelectedItem as VersionItem)?.Key;
    }

    private void PopulateVariantCombo()
    {
        var pickedVersion = SelectedVersion() ?? LatestKey;
        var variantKeys = WineRunnersClient.VariantsFor(_releases, pickedVersion);
        var items = variantKeys.Select(v => new VariantItem(v, WineRunnersClient.VariantLabel(v))).ToList();
        VariantCombo.ItemsSource = items;
        VariantCombo.IsEnabled = items.Count > 0;
        if (items.Count == 0)
        {
            VariantCombo.SelectedIndex = -1;
            return;
        }

        var preferred = _initialVariant;
        var idx = items.FindIndex(v => v.Key.Equals(preferred, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            idx = items.FindIndex(v => v.Key.Equals(WineRunnersClient.DefaultVariant, StringComparison.OrdinalIgnoreCase));
        VariantCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private async void OnRetry(object? sender, RoutedEventArgs e)
    {
        try
        {
            await LoadReleasesAsync();
        }
        catch
        {
            /* LoadReleasesAsync already surfaces errors via ErrorText */
        }
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        try
        {
            await OnSaveAsync();
        }
        catch (Exception ex)
        {
            Log.Write(string.Format(LogText.Wine.LinuxSetupFailedFormat, ex.Message));
            ErrorText.Text = string.Format(UiText.Dialog.LinuxSetupFailedFormat, ex.Message);
            ErrorText.IsVisible = true;
            SaveButton.IsEnabled = true;
        }
    }

    private async Task OnSaveAsync()
    {
        var useBundled = BundledModeRadio.IsChecked == true;
        var installFonts = InstallFontsPill.IsChecked == true;
        var applyTheme = ApplyThemePill.IsChecked == true;
        var settings = SettingsService.Load();
        var wasBundled = settings.WineMode.Equals("Bundled", StringComparison.OrdinalIgnoreCase);
        var fontsWereInstalled = settings.WineInstallFonts;
        var themeWasApplied = settings.WineApplyTheme;
        settings.WineMode = useBundled ? "Bundled" : "System";
        settings.WineInstallFonts = installFonts;
        settings.WineApplyTheme = applyTheme;

        if (!installFonts && fontsWereInstalled && Directory.Exists(WineService.FontsDir))
        {
            var confirm = new AppDialog(
                UiText.Dialog.LinuxDeleteFontsTitle,
                string.Format(UiText.Dialog.LinuxDeleteFontsBody, WineService.FontsDir),
                UiText.Button.WineDelete, UiText.Button.WineKeep);
            await confirm.ShowDialog(this);
            if (confirm.Result == UiText.Button.WineDelete)
                TryDeleteDir(WineService.FontsDir);
        }

        if (!useBundled)
        {
            var systemPrefix = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".wine");
            if (!installFonts && fontsWereInstalled && SystemPrefixFontsInstalled(systemPrefix))
            {
                var info = new AppDialog(
                    UiText.Dialog.LinuxSystemFontsPersistTitle,
                    UiText.Dialog.LinuxSystemFontsPersistBody,
                    UiText.Button.Ok);
                await info.ShowDialog(this);
            }

            if (!applyTheme && themeWasApplied && SystemPrefixThemeApplied(systemPrefix))
            {
                var info = new AppDialog(
                    UiText.Dialog.LinuxSystemThemePersistTitle,
                    UiText.Dialog.LinuxSystemThemePersistBody,
                    UiText.Button.Ok);
                await info.ShowDialog(this);
            }
        }

        if (!useBundled)
        {
            if (wasBundled && Directory.Exists(WineService.PrefixesDir))
            {
                var confirm = new AppDialog(
                    UiText.Dialog.LinuxDeleteBundledTitle,
                    string.Format(UiText.Dialog.LinuxDeleteBundledBody, WineService.PrefixesDir),
                    UiText.Button.WineDelete, UiText.Button.WineKeep);
                await confirm.ShowDialog(this);
                if (confirm.Result == UiText.Button.WineDelete)
                {
                    TryDeleteDir(WineService.PrefixesDir);
                    TryDeleteDir(WineService.FallbackPrefixDir);
                }
            }

            TryDeleteDir(WineService.RunnersDir);
        }
        else
        {
            var pickedVersion = SelectedVersion() ?? LatestKey;
            var pickedVariant = SelectedVariant() ?? WineRunnersClient.DefaultVariant;
            var release = WineRunnersClient.PickRelease(_releases, pickedVersion, pickedVariant);
            if (release is null)
            {
                ErrorText.Text = UiText.Dialog.LinuxNoReleases;
                ErrorText.IsVisible = true;
                RetryButton.IsVisible = true;
                return;
            }

            if (!HasEnoughDiskSpace(out var freeGib))
            {
                ErrorText.Text = string.Format(DisplayCulture.Current, UiText.Dialog.LinuxDiskSpaceInsufficientFormat, RequiredDiskGib, freeGib, WineService.LinuxDir);
                ErrorText.IsVisible = true;
                return;
            }

            if (!EnsurePrefixLocation())
                return;

            settings.WineVersion = pickedVersion;
            settings.WineVariant = release.Variant;
            SettingsService.Save(settings);

            SaveButton.IsEnabled = false;
            RetryButton.IsVisible = false;
            ErrorText.IsVisible = false;
            ProgressPanel.IsVisible = true;
            ProgressText.Text = string.Format(UiText.Dialog.LinuxDownloadingArchiveFormat, release.ArchiveName);
            ProgressBar.Value = 0;

            var progress = new Progress<double>(p => ProgressBar.Value = p * 100);
            _downloadCts = new CancellationTokenSource();
            var runner = await WineRunnersClient.DownloadAndInstallAsync(release, progress, _downloadCts.Token);

            SaveButton.IsEnabled = true;
            if (runner is null)
            {
                ProgressPanel.IsVisible = false;
                ErrorText.Text = UiText.Dialog.LinuxDownloadFailed;
                ErrorText.IsVisible = true;
                RetryButton.IsVisible = true;
                return;
            }

            ProgressPanel.IsVisible = false;
        }

        if (installFonts && !FontsInstalled())
            await RunFontsDownloadAsync();

        settings.LinuxSetupCompleted = true;
        SettingsService.Save(settings);

        if (applyTheme)
        {
            var isDark = Application.Current?.ActualThemeVariant == ThemeVariant.Dark;
            _ = WinePrefixTheme.ApplyAsync(isDark, true);
        }

        Close();
    }

    private async Task RunFontsDownloadAsync()
    {
        SaveButton.IsEnabled = false;
        RetryButton.IsVisible = false;
        ErrorText.IsVisible = false;
        ProgressPanel.IsVisible = true;
        ProgressText.Text = UiText.Dialog.LinuxDownloadingFonts;
        ProgressBar.Value = 0;
        var fontsProgress = new Progress<double>(p => ProgressBar.Value = p * 100);
        _downloadCts ??= new CancellationTokenSource();
        await WineFontsClient.EnsureDownloadedAsync(fontsProgress, _downloadCts.Token);
        SaveButton.IsEnabled = true;
    }

    private void OnCancel(object? sender, RoutedEventArgs e)
    {
        _downloadCts?.Cancel();
        Close();
    }

    private bool EnsurePrefixLocation()
    {
        var defaultOk = WineService.SupportsWinePrefix(WineService.DefaultPrefixDir);
        double tmpFreeGib = 0;
        try
        {
            tmpFreeGib = new DriveInfo(Path.GetPathRoot("/tmp") ?? "/").AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
        }
        catch
        {
            /* leave as 0 */
        }

        var tmpOk = WineService.SupportsWinePrefix("/tmp") && tmpFreeGib >= 5;

        var chosen = defaultOk ? WineService.DefaultPrefixDir
            : tmpOk ? WineService.FallbackPrefixDir
            : null;

        if (chosen == null)
        {
            ErrorText.Text = string.Format(DisplayCulture.Current, UiText.Dialog.LinuxPrefixLocationFailedFormat, tmpFreeGib);
            ErrorText.IsVisible = true;
            return false;
        }

        try
        {
            Directory.CreateDirectory(chosen);
        }
        catch (Exception ex)
        {
            Log.Write(string.Format(LogText.Wine.PrefixCreateFailedFormat, chosen, ex.Message));
            ErrorText.Text = string.Format(UiText.Dialog.LinuxPrefixCreateFailedFormat, chosen, ex.Message);
            ErrorText.IsVisible = true;
            return false;
        }

        return true;
    }

    private static bool HasEnoughDiskSpace(out double freeGib)
    {
        freeGib = 0;
        try
        {
            var dir = Directory.Exists(WineService.LinuxDir)
                ? WineService.LinuxDir
                : Path.GetDirectoryName(WineService.LinuxDir.TrimEnd(Path.DirectorySeparatorChar)) ?? AppContext.BaseDirectory;
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir)) ?? "/");
            freeGib = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
            return drive.AvailableFreeSpace >= RequiredDiskGibBytes;
        }
        catch
        {
            return true;
        }
    }

    private static bool SystemPrefixFontsInstalled(string systemPrefix)
    {
        return File.Exists(Path.Combine(systemPrefix, ".apportia-fonts-applied"));
    }

    private static bool SystemPrefixThemeApplied(string systemPrefix)
    {
        var userReg = Path.Combine(systemPrefix, "user.reg");
        if (!File.Exists(userReg))
            return false;
        try
        {
            return File.ReadAllText(userReg).Contains("Software\\\\Apportia", StringComparison.Ordinal);
        }
        catch
        {
            /* transient read failure — better to skip the hint than to falsely warn */
            return false;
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
            /* best-effort; leftover files are harmless */
        }
    }

    private sealed record VersionItem(string Key, string Label)
    {
        public override string ToString()
        {
            return Label;
        }
    }

    private sealed record VariantItem(string Key, string Label)
    {
        public override string ToString()
        {
            return Label;
        }
    }
}

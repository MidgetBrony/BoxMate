using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input.Platform;
using Avalonia.Media;
using BoxMate.Models;
using BoxMate.Services;

namespace BoxMate;

public partial class MainWindow : Window
{
    private const string OfficialCatalogue = "https://api.github.com/repos/MidgetBrony/BoxMate-Mods/contents/manifest.json?ref=main";
    private const string BoxroomSteamUri = "steam://run/4335460";
    private const string BoxroomModdingDiscordUri = "https://discord.gg/M2ebcaTEMe";
    private readonly SettingsService _settingsService = new();
    private readonly ManifestService _manifestService = new();
    private readonly InstallationService _installationService = new();
    private readonly MelonLoaderService _melonLoaderService = new();
    private readonly GitHubAuthService _gitHubAuthService = new();
    private readonly SelfUpdateService _selfUpdateService = new();
    private string? _gitHubToken;
    private BoxMateUpdate? _availableUpdate;
    private UpdateFailureReport? _updateFailureReport;
    private BoxMateSettings _settings = new();
    private IReadOnlyList<ResolvedPackage> _packages = [];
    private bool _renderingPackages;
    private bool _busy;

    public MainWindow()
    {
        InitializeComponent();
        Title = $"BoxMate v{SelfUpdateService.CurrentVersion}";
        Opened += MainWindow_OnOpened;
    }

    private async void MainWindow_OnOpened(object? sender, EventArgs e)
    {
        _settings = await _settingsService.LoadAsync();
        if (!ValidateGameFolder(_settings.GameFolder))
        {
            var detectedFolder = SteamGameLocator.FindBoxroomFolder();
            if (detectedFolder is not null)
            {
                _settings.GameFolder = detectedFolder;
                await _settingsService.SaveAsync(_settings);
            }
        }
        _gitHubToken = _gitHubAuthService.LoadToken();
        ApplyGitHubAuthentication();
        UpdateMelonLoaderStatus();
        UpdateGitHubStatus();
        LinuxSetupPanel.IsVisible = OperatingSystem.IsLinux();
        var previousUpdate = SelfUpdateLog.ReadLatestFailure();
        if (previousUpdate?.Interrupted == true)
        {
            // The helper may still be recording success just after starting this instance.
            await Task.Delay(750);
            previousUpdate = SelfUpdateLog.ReadLatestFailure();
        }
        ShowUpdateFailure(previousUpdate);
        await CheckForBoxMateUpdateAsync();
        await RefreshManifestsAsync();
    }

    private async void RefreshButton_OnClick(object? sender, RoutedEventArgs e) => await RefreshManifestsAsync();

    private async void SettingsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(_settings, _packages);
        var updated = await dialog.ShowDialog<BoxMateSettings?>(this);
        if (updated is null) return;
        var refresh = !_settings.ManifestUrls.SequenceEqual(updated.ManifestUrls, StringComparer.OrdinalIgnoreCase) ||
            !ChannelsMatch(_settings.PackageChannels, updated.PackageChannels);
        _settings = updated;
        await _settingsService.SaveAsync(_settings);
        UpdateMelonLoaderStatus();
        RenderPackages();
        if (refresh) await RefreshManifestsAsync();
    }

    private static bool ChannelsMatch(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right) =>
        left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) &&
            ReleaseChannels.Normalize(value) == ReleaseChannels.Normalize(pair.Value));

    private async void PackageChannel_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_renderingPackages || sender is not ComboBox { Tag: string packageId, SelectedItem: string selected }) return;
        _settings.PackageChannels ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var channel = ReleaseChannels.Normalize(selected);
        if (ReleaseChannels.ForPackage(_settings, packageId) == channel) return;
        if (channel == "Stable") _settings.PackageChannels.Remove(packageId);
        else _settings.PackageChannels[packageId] = channel;
        await _settingsService.SaveAsync(_settings);
        RenderPackages();
        await RefreshManifestsAsync();
    }

    private void LaunchBoxroomButton_OnClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(BoxroomSteamUri) { UseShellExecute = true });
            SetStatus("Asked Steam to launch BOXROOM (App ID 4335460).");
        }
        catch (Exception ex)
        {
            SetStatus($"Could not open Steam: {ex.Message}");
        }
    }

    private void OpenModsFolderButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var gameRoot = _settings.GameFolder.Trim();
        if (!ValidateGameFolder(gameRoot))
        {
            SetStatus("Choose a valid BOXROOM folder first.");
            return;
        }

        try
        {
            var modsFolder = Path.Combine(gameRoot, "Mods");
            Directory.CreateDirectory(modsFolder);
            OpenWithSystem(modsFolder);
            SetStatus("Opened the BOXROOM Mods folder.");
        }
        catch (Exception ex) { SetStatus($"Could not open the Mods folder: {ex.Message}"); }
    }

    private void OpenLatestLogButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var gameRoot = _settings.GameFolder.Trim();
        if (!ValidateGameFolder(gameRoot))
        {
            SetStatus("Choose a valid BOXROOM folder first.");
            return;
        }

        var latestLog = Path.Combine(gameRoot, "MelonLoader", "Latest.log");
        if (!File.Exists(latestLog))
        {
            SetStatus("Latest.log was not found. Launch BOXROOM with MelonLoader once, then try again.");
            return;
        }

        try
        {
            OpenWithSystem(latestLog);
            SetStatus("Opened MelonLoader/Latest.log.");
        }
        catch (Exception ex) { SetStatus($"Could not open Latest.log: {ex.Message}"); }
    }

    private static void OpenWithSystem(string path) =>
        Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });

    private void DiscordButton_OnClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(BoxroomModdingDiscordUri) { UseShellExecute = true });
            SetStatus("Opened the BOXROOM Modding Discord invite.");
        }
        catch (Exception ex) { SetStatus($"Could not open Discord: {ex.Message}"); }
    }

    private async void InstallMelonLoaderButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(_settings.GameFolder) || !File.Exists(Path.Combine(_settings.GameFolder, "BOXROOM.exe")))
        {
            SetStatus("Choose the folder containing BOXROOM.exe first.");
            return;
        }
        await RunBusyAsync(async () =>
        {
            await EnsureGitHubTokenFreshAsync();
            var version = await _melonLoaderService.InstallLatestAsync(_settings.GameFolder,
                message => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(message)));
            UpdateMelonLoaderStatus();
            RenderPackages();
            if (OperatingSystem.IsLinux())
            {
                var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                if (clipboard is not null) await clipboard.SetTextAsync(MelonLoaderService.ProtonLaunchOption);
                SetStatus($"MelonLoader {version} installed. Proton launch option copied; paste it into BOXROOM's Steam properties.");
            }
            else SetStatus($"MelonLoader {version} installed. Launch BOXROOM once before installing mods.");
        });
    }

    private async void CopyProtonLaunchOptionButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) { SetStatus("Clipboard is unavailable."); return; }
        await clipboard.SetTextAsync(MelonLoaderService.ProtonLaunchOption);
        SetStatus("Copied the Proton launch option. Paste it into Steam > BOXROOM > Properties > Launch Options.");
    }

    private async void GitHubSignInButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(_gitHubToken))
        {
            _gitHubAuthService.SignOut();
            _gitHubToken = null;
            ApplyGitHubAuthentication();
            UpdateGitHubStatus();
            SetStatus("Signed out of GitHub. Cached anonymous access remains available.");
            return;
        }

        await RunBusyAsync(async () =>
        {
            _gitHubToken = await _gitHubAuthService.SignInAsync(prompt =>
            {
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    ToolTip.SetTip(GitHubSignInButton, $"Enter code {prompt.UserCode} in the browser");
                    SetStatus($"GitHub code {prompt.UserCode} copied. Complete sign-in in your browser.");
                    var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
                    if (clipboard is not null) _ = clipboard.SetTextAsync(prompt.UserCode);
                });
            });
            ApplyGitHubAuthentication();
            UpdateGitHubStatus();
            SetStatus("Signed in to GitHub. Release lookup limit is now 5,000 per hour.");
            await RefreshManifestsAsync();
        });
    }

    private async void InstallButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string packageId }) return;
        var requested = _packages.FirstOrDefault(package => package.Manifest.Id.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (requested is null) return;
        if (!InstallationService.IsTool(requested) && !ValidateGameFolder(_settings.GameFolder))
        {
            SetStatus("Choose a valid BOXROOM folder before installing.");
            return;
        }
        var reinstall = _installationService.GetPackageStatus(requested, _settings.GameFolder) == PackageInstallStatus.Current;
        await RunBusyAsync(async () =>
        {
            var needsMelonLoader = !InstallationService.IsTool(requested) &&
                !string.IsNullOrWhiteSpace(requested.Manifest.Requirements.MelonLoader);
            if (needsMelonLoader && !_melonLoaderService.IsInstalled(_settings.GameFolder))
            {
                SetStatus("Installing required MelonLoader...");
                await _melonLoaderService.InstallLatestAsync(_settings.GameFolder,
                    message => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(message)));
                UpdateMelonLoaderStatus();
            }
            SetStatus("Resolving required mods...");
            var installed = await _installationService.InstallPackageAsync(
                _packages, packageId, _settings.GameFolder,
                message => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(message)),
                forceRequestedPackage: reinstall);
            SetStatus(reinstall
                ? $"Reinstalled {requested.Manifest.Name}."
                : installed.Count == 0 ? "Everything is already current." : $"Installed {string.Join(", ", installed)}.");
            RenderPackages();
        });
    }

    private async void UpdateAllButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var updates = GetAvailableUpdates();
        if (updates.Count == 0)
        {
            SetStatus("Everything is already current.");
            RenderPackages();
            return;
        }

        if (updates.Any(package => !InstallationService.IsTool(package)) &&
            !ValidateGameFolder(_settings.GameFolder))
        {
            SetStatus("Choose a valid BOXROOM folder before updating mods.");
            return;
        }

        await RunBusyAsync(async () =>
        {
            var modUpdates = updates.Where(package => !InstallationService.IsTool(package)).ToList();
            var needsMelonLoader = modUpdates.Any(package =>
                !string.IsNullOrWhiteSpace(package.Manifest.Requirements.MelonLoader));
            if (needsMelonLoader && !_melonLoaderService.IsInstalled(_settings.GameFolder))
            {
                SetStatus("Installing required MelonLoader...");
                await _melonLoaderService.InstallLatestAsync(_settings.GameFolder,
                    message => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(message)));
                UpdateMelonLoaderStatus();
            }

            var completed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var package in updates)
            {
                // An earlier package may have updated this one as a dependency.
                if (_installationService.GetPackageStatus(package, _settings.GameFolder) != PackageInstallStatus.Outdated)
                    continue;

                var installed = await _installationService.InstallPackageAsync(
                    _packages, package.Manifest.Id, _settings.GameFolder,
                    message => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(message)));
                foreach (var name in installed) completed.Add(name);
            }

            SetStatus(completed.Count == 0
                ? "Everything is already current."
                : $"Updated {string.Join(", ", completed.OrderBy(name => name))}.");
            RenderPackages();
        });
    }

    private void OpenToolButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string packageId }) return;
        var package = _packages.FirstOrDefault(item => item.Manifest.Id.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (package is null) return;
        try
        {
            _installationService.LaunchTool(package);
            SetStatus($"Opened {package.Manifest.Name}.");
        }
        catch (Exception ex) { SetStatus($"Error: {ex.Message}"); }
    }

    private void OpenReadmeButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string readmeUrl } ||
            !Uri.TryCreate(readmeUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            SetStatus("Opened the project README.");
        }
        catch (Exception ex) { SetStatus($"Could not open the project README: {ex.Message}"); }
    }

    private async void UninstallButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string packageId }) return;
        var package = _packages.FirstOrDefault(item => item.Manifest.Id.Equals(packageId, StringComparison.OrdinalIgnoreCase));
        if (package is null || !await ConfirmAsync("Uninstall package?",
                InstallationService.IsTool(package)
                    ? $"Remove {package.Manifest.Name}? Only files installed by BoxMate will be removed."
                    : $"Remove {package.Manifest.Name} from BOXROOM? Only files recorded by BoxMate will be removed.")) return;
        await RunBusyAsync(async () =>
        {
            var removed = await _installationService.UninstallPackageAsync(_packages, packageId, _settings.GameFolder,
                message => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(message)));
            SetStatus($"Uninstalled {removed}.");
            RenderPackages();
        });
    }

    private async void UpdateBoxMateButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_availableUpdate is null) return;
        await RunBusyAsync(async () =>
        {
            ShowUpdateFailure(null);
            try
            {
                await _selfUpdateService.StartUpdateAsync(_availableUpdate,
                    message => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(message)));
            }
            catch (SelfUpdateException error)
            {
                ShowUpdateFailure(error.Report);
                SetStatus("BoxMate update failed. Copy the report for support.");
                return;
            }
            SetStatus("Update ready. Restarting BoxMate...");
            if (Avalonia.Application.Current?.ApplicationLifetime is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime desktop)
                desktop.Shutdown();
        });
    }

    private void ShowUpdateFailure(UpdateFailureReport? report)
    {
        _updateFailureReport = report;
        UpdateFailureText.Text = report?.Interrupted == true
            ? "The last BoxMate update did not finish."
            : "A BoxMate update failed.";
        UpdateFailurePanel.IsVisible = report is not null;
    }

    private async void CopyUpdateReportButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (_updateFailureReport is null) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            SetStatus("Clipboard is unavailable. See BoxMate's local Logs folder for the updater log.");
            return;
        }

        try
        {
            await clipboard.SetTextAsync(_updateFailureReport.ForDiscord());
            SetStatus("Copied update report. Paste it into the bug-report channel in BOXROOM Modding Discord.");
        }
        catch (Exception)
        {
            SetStatus("Could not copy the update report. See BoxMate's local Logs folder.");
        }
    }

    private async Task RefreshManifestsAsync()
    {
        await RunBusyAsync(async () =>
        {
            var sources = new[] { OfficialCatalogue }.Concat(_settings.ManifestUrls);
            var authenticationWasCleared = await EnsureGitHubTokenFreshAsync();
            try
            {
                _packages = await ResolvePackagesAsync(sources);
            }
            catch (GitHubAuthenticationException) when (!string.IsNullOrWhiteSpace(_gitHubToken))
            {
                var refreshedToken = await _gitHubAuthService.RefreshAccessTokenAsync();
                if (!string.IsNullOrWhiteSpace(refreshedToken))
                {
                    _gitHubToken = refreshedToken;
                    ApplyGitHubAuthentication();
                    UpdateGitHubStatus();
                    _packages = await ResolvePackagesAsync(sources);
                }
                else
                {
                    _gitHubAuthService.SignOut();
                    _gitHubToken = null;
                    ApplyGitHubAuthentication();
                    UpdateGitHubStatus();
                    authenticationWasCleared = true;
                    _packages = await ResolvePackagesAsync(sources);
                }
            }
            await _settingsService.SaveAsync(_settings);
            RenderPackages();
            SetStatus(_manifestService.LastWarnings.Count > 0
                ? $"Catalogue refreshed with {_manifestService.LastWarnings.Count} unavailable entr{(_manifestService.LastWarnings.Count == 1 ? "y" : "ies")}. Other projects and BoxMate updates remain available."
                : authenticationWasCleared
                ? "GitHub sign-in expired and could not be renewed. Catalogue refreshed anonymously; sign in again to restore the higher limit."
                : "Manifests and GitHub releases refreshed.");
        });
    }

    private Task<IReadOnlyList<ResolvedPackage>> ResolvePackagesAsync(IEnumerable<string> sources) =>
        _manifestService.ResolveAllAsync(sources,
            message => Avalonia.Threading.Dispatcher.UIThread.Post(() => SetStatus(message)), _settings.PackageChannels);

    private async Task CheckForBoxMateUpdateAsync()
    {
        try
        {
            await EnsureGitHubTokenFreshAsync();
            _availableUpdate = await _selfUpdateService.CheckAsync();
            UpdateBoxMateButton.IsVisible = _availableUpdate is not null;
            if (_availableUpdate is not null)
            {
                ToolTip.SetTip(UpdateBoxMateButton,
                    $"Update BoxMate to v{_availableUpdate.Version} — download, verify, install, and restart");
            }
        }
        catch (Exception ex)
        {
            UpdateBoxMateButton.IsVisible = false;
            ToolTip.SetTip(UpdateBoxMateButton, $"Update check failed: {ex.Message}");
        }
    }

    private void RenderPackages()
    {
        var validRoot = ValidateGameFolder(_settings.GameFolder);
        bool IsSubscribed(ResolvedPackage package) => _settings.ManifestUrls.Any(source =>
            source.Equals(package.ManifestUrl, StringComparison.OrdinalIgnoreCase) ||
            source.TrimEnd('/').Equals(package.Manifest.Repository.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
        var visiblePackages = _packages.Where(package => !package.IsDeprecated ||
            ((InstallationService.IsTool(package) || validRoot) && _installationService.IsRecordedInstalled(package, _settings.GameFolder)));
        var cards = visiblePackages.OrderBy(package => package.IsDeprecated ? 0 : package.IsCatalogueEntry || IsSubscribed(package) ? 1 : 2)
            .ThenBy(package => package.Manifest.Name)
            .Select(package => PackageCard.From(package, IsSubscribed(package), InstallationService.IsTool(package) || validRoot
                ? _installationService.GetPackageStatus(package, _settings.GameFolder)
                : PackageInstallStatus.NotConfigured,
                InstallationService.IsTool(package) || validRoot ? _installationService.GetRecordedVersion(package, _settings.GameFolder) : string.Empty,
                _packages, ReleaseChannels.ForPackage(_settings, package.Manifest.Id))).ToList();
        _renderingPackages = true;
        PackageList.ItemsSource = cards;
        _renderingPackages = false;
        var toolCount = cards.Count(card => card.IsTool);
        var modCount = cards.Count - toolCount;
        var updateCount = GetAvailableUpdates().Count;
        ManifestSummaryText.Text = $"{modCount} mod{(modCount == 1 ? string.Empty : "s")} · {toolCount} tool{(toolCount == 1 ? string.Empty : "s")}" +
            (updateCount == 0 ? string.Empty : $" · {updateCount} update{(updateCount == 1 ? string.Empty : "s")} available");
        UpdateAllButton.Content = updateCount == 1 ? "Update 1 package" : $"Update all {updateCount}";
        UpdateAllButton.IsVisible = updateCount > 0;
        UpdateAllButton.IsEnabled = updateCount > 0 && !_busy;
    }

    private List<ResolvedPackage> GetAvailableUpdates()
    {
        var validRoot = ValidateGameFolder(_settings.GameFolder);
        return _packages.Where(package =>
                !package.IsDeprecated &&
                (InstallationService.IsTool(package) || validRoot) &&
                _installationService.GetPackageStatus(package, _settings.GameFolder) == PackageInstallStatus.Outdated)
            .ToList();
    }

    private async Task RunBusyAsync(Func<Task> work)
    {
        _busy = true;
        BusyProgress.IsVisible = true;
        RefreshButton.IsEnabled = false;
        UpdateAllButton.IsEnabled = false;
        try { await work(); }
        catch (Exception ex) { SetStatus($"Error: {ex.Message}"); }
        finally
        {
            _busy = false;
            BusyProgress.IsVisible = false;
            RefreshButton.IsEnabled = true;
            UpdateAllButton.IsEnabled = GetAvailableUpdates().Count > 0;
        }
    }

    private void UpdateMelonLoaderStatus()
    {
        var root = _settings.GameFolder.Trim();
        var validRoot = ValidateGameFolder(root);
        var installed = _melonLoaderService.IsInstalled(root);
        MelonLoaderIcon.Opacity = installed ? 1 : 0.28;
        MelonLoaderStatusDot.Background = new SolidColorBrush(Color.Parse(installed ? "#70D6B2" : "#687386"));
        OpenModsFolderButton.IsEnabled = validRoot;
        OpenLatestLogButton.IsEnabled = validRoot && File.Exists(Path.Combine(root, "MelonLoader", "Latest.log"));
        ToolTip.SetTip(MelonLoaderButton, installed
            ? "MelonLoader is installed — click to update or reinstall"
            : validRoot
                ? "MelonLoader is not installed — click to install"
                : "Choose your BOXROOM folder in Settings, then click to install MelonLoader");
        ToolTip.SetTip(OpenLatestLogButton, OpenLatestLogButton.IsEnabled
            ? "Open MelonLoader Latest.log"
            : "Latest.log is not available yet");
    }

    private void ApplyGitHubAuthentication()
    {
        ManifestService.SetGitHubToken(_gitHubToken);
        MelonLoaderService.SetGitHubToken(_gitHubToken);
        SelfUpdateService.SetGitHubToken(_gitHubToken);
    }

    private async Task<bool> EnsureGitHubTokenFreshAsync()
    {
        if (string.IsNullOrWhiteSpace(_gitHubToken)) return false;
        string? validToken;
        try
        {
            validToken = await _gitHubAuthService.GetValidAccessTokenAsync();
        }
        catch
        {
            _gitHubAuthService.SignOut();
            validToken = null;
        }
        if (string.Equals(validToken, _gitHubToken, StringComparison.Ordinal)) return false;

        _gitHubToken = validToken;
        ApplyGitHubAuthentication();
        UpdateGitHubStatus();
        return string.IsNullOrWhiteSpace(validToken);
    }

    private void UpdateGitHubStatus()
    {
        var signedIn = !string.IsNullOrWhiteSpace(_gitHubToken);
        GitHubIconPath.Fill = new SolidColorBrush(Color.Parse(signedIn ? "#70D6B2" : "#687386"));
        ToolTip.SetTip(GitHubSignInButton, signedIn ? "GitHub signed in — click to sign out" : "Sign in with GitHub");
    }

    private static bool ValidateGameFolder(string path) => Directory.Exists(path) &&
        (File.Exists(Path.Combine(path, "BOXROOM.exe")) || Directory.Exists(Path.Combine(path, "MelonLoader")));
    private void SetStatus(string message)
    {
        StatusText.Text = message;
        var severity = GetStatusSeverity(message);
        (string foreground, string background) = severity switch
        {
            StatusSeverity.Error => ("#FF7B86", "#351B24"),
            StatusSeverity.Warning => ("#F3C969", "#342B19"),
            StatusSeverity.Success => ("#70D6B2", "#173029"),
            _ => ("#94A0B5", "#151A24")
        };
        StatusText.Foreground = new SolidColorBrush(Color.Parse(foreground));
        StatusText.FontWeight = severity == StatusSeverity.Normal ? FontWeight.Normal : FontWeight.SemiBold;
        StatusBar.Background = new SolidColorBrush(Color.Parse(background));
    }

    private static StatusSeverity GetStatusSeverity(string message)
    {
        if (message.StartsWith("Error:", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Could not", StringComparison.OrdinalIgnoreCase) ||
            message.Contains(" failed", StringComparison.OrdinalIgnoreCase))
            return StatusSeverity.Error;

        if (message.StartsWith("Choose ", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("unavailable", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("expired", StringComparison.OrdinalIgnoreCase))
            return StatusSeverity.Warning;

        if (message.StartsWith("Installed ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Updated ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Reinstalled ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Uninstalled ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Opened ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Copied ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Signed ", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Manifests and GitHub releases refreshed", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Update ready", StringComparison.OrdinalIgnoreCase))
            return StatusSeverity.Success;

        return StatusSeverity.Normal;
    }

    private enum StatusSeverity { Normal, Success, Warning, Error }

    private async Task<bool> ConfirmAsync(string title, string message)
    {
        var dialog = new Window
        {
            Title = title, Width = 440, Height = 190, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#191E29"))
        };
        var cancel = new Button { Content = "Cancel", MinWidth = 90 };
        var confirm = new Button { Content = "Uninstall", MinWidth = 100 };
        cancel.Click += (_, _) => dialog.Close(false);
        confirm.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(22), Spacing = 18,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 10, Children = { cancel, confirm }
                }
            }
        };
        return await dialog.ShowDialog<bool>(this);
    }
}

public sealed class PackageCard
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Description { get; init; }
    public required string VersionLabel { get; init; }
    public required string RequirementsLabel { get; init; }
    public required string DependencyLabel { get; init; }
    public required string SourceLabel { get; init; }
    public required string Status { get; init; }
    public required string ActionLabel { get; init; }
    public required IBrush CardBrush { get; init; }
    public required IBrush NameBrush { get; init; }
    public required IBrush BadgeBrush { get; init; }
    public required IBrush StatusBrush { get; init; }
    public bool ShowInstallAction { get; init; }
    public bool CanInstall { get; init; }
    public bool CanUninstall { get; init; }
    public bool CanLaunch { get; init; }
    public bool IsTool { get; init; }
    public bool IsExperimental { get; init; }
    public bool IsEarlyChannel { get; init; }
    public bool ShowChannelOption { get; init; }
    public IReadOnlyList<string> ChannelOptions => ReleaseChannels.Choices;
    public required string SelectedChannel { get; init; }
    public required string AvailableChannelLabel { get; init; }
    public required string ReadmeUrl { get; init; }
    public bool HasReadme => !string.IsNullOrWhiteSpace(ReadmeUrl);

    public static PackageCard From(ResolvedPackage package, bool subscribed, PackageInstallStatus status, string recordedVersion,
        IReadOnlyCollection<ResolvedPackage> allPackages, string selectedChannel)
    {
        var manifest = package.Manifest;
        var isTool = InstallationService.IsTool(package);
        var requirements = new List<string>();
        if (!string.IsNullOrWhiteSpace(manifest.Requirements.MelonLoader)) requirements.Add($"MelonLoader {manifest.Requirements.MelonLoader}+");
        if (!string.IsNullOrWhiteSpace(manifest.Requirements.GameVersion)) requirements.Add($"BOXROOM {manifest.Requirements.GameVersion}");
        var requiredMods = manifest.Dependencies
            .Where(dependency => dependency.Required)
            .Select(dependency => ResolveDependencyName(dependency.Manifest, allPackages))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new PackageCard
        {
            Id = manifest.Id,
            Name = manifest.Name,
            Description = package.IsDeprecated && !string.IsNullOrWhiteSpace(package.Replacement)
                ? $"{manifest.Description} Replacement: {package.Replacement}."
                : manifest.Description,
            VersionLabel = package.IsDeprecated ? "DEPRECATED" : $"v{package.Version}",
            RequirementsLabel = isTool ? $"Desktop tool · {(OperatingSystem.IsWindows() ? "Windows" : "Linux")}" :
                requirements.Count == 0 ? "No declared runtime requirements" : "Runtime: " + string.Join(" · ", requirements),
            DependencyLabel = requiredMods.Count == 0 ? (isTool ? "Installed separately from BOXROOM" : "No required mods") : "Requires " + string.Join(" · ", requiredMods),
            SourceLabel = subscribed ? $"Added repository · {manifest.Author}" :
                package.IsCatalogueEntry ? $"Official catalogue · {manifest.Author}" : $"Required dependency · {manifest.Author}",
            Status = package.IsDeprecated ? $"Installed v{recordedVersion} · no longer supported" : status switch
            {
                PackageInstallStatus.Current => "Installed and current",
                PackageInstallStatus.Outdated => "Update available",
                PackageInstallStatus.Modified => "Installed files are missing",
                PackageInstallStatus.NotConfigured => isTool ? "Ready to install" : "Choose your BOXROOM folder",
                _ => "Not installed"
            },
            ActionLabel = status == PackageInstallStatus.Current ? "Reinstall" : status == PackageInstallStatus.Outdated ? "Update" : status == PackageInstallStatus.Modified ? "Repair" : "Install",
            SelectedChannel = selectedChannel,
            AvailableChannelLabel = selectedChannel == package.ReleaseChannel ? string.Empty : $"Using {package.ReleaseChannel}",
            ReadmeUrl = ResolveReadmeUrl(manifest.Repository),
            ShowChannelOption = !package.IsDeprecated,
            IsExperimental = manifest.Experimental,
            IsEarlyChannel = package.ReleaseChannel != "Stable",
            CardBrush = new SolidColorBrush(Color.Parse(package.IsDeprecated ? "#3A2026" : manifest.Experimental || package.ReleaseChannel != "Stable" ? "#352344" : "#242B39")),
            NameBrush = new SolidColorBrush(Color.Parse(package.IsDeprecated ? "#FF7B86" : "#F3F5F8")),
            BadgeBrush = new SolidColorBrush(Color.Parse(package.IsDeprecated ? "#7A2933" : "#314238")),
            StatusBrush = new SolidColorBrush(Color.Parse(package.IsDeprecated ? "#FF7B86" : "#70D6B2")),
            ShowInstallAction = !package.IsDeprecated,
            CanInstall = !package.IsDeprecated && status is not PackageInstallStatus.NotConfigured,
            CanUninstall = package.IsDeprecated || status is PackageInstallStatus.Current or PackageInstallStatus.Outdated or PackageInstallStatus.Modified,
            CanLaunch = isTool && status is PackageInstallStatus.Current,
            IsTool = isTool
        };
    }

    private static string ResolveReadmeUrl(string repository)
    {
        var value = repository.Trim();
        if (!value.Contains("://", StringComparison.Ordinal) &&
            value.Split('/', StringSplitOptions.RemoveEmptyEntries).Length == 2)
            value = $"https://github.com/{value}";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)) return string.Empty;
        return new UriBuilder(uri) { Fragment = "readme" }.Uri.AbsoluteUri;
    }

    private static string ResolveDependencyName(string manifestUrl, IReadOnlyCollection<ResolvedPackage> allPackages)
    {
        if (Uri.TryCreate(manifestUrl, UriKind.Absolute, out var dependencyUri))
        {
            var resolved = allPackages.FirstOrDefault(candidate =>
                Uri.TryCreate(candidate.ManifestUrl, UriKind.Absolute, out var candidateUri) &&
                Uri.Compare(dependencyUri, candidateUri, UriComponents.HttpRequestUrl, UriFormat.SafeUnescaped,
                    StringComparison.OrdinalIgnoreCase) == 0);
            if (resolved is not null)
                return resolved.Manifest.Name;

            var segments = dependencyUri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length >= 2)
            {
                var repositoryName = dependencyUri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
                    ? segments[1]
                    : segments[^1];
                if (!repositoryName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase))
                    return Uri.UnescapeDataString(repositoryName).Replace('-', ' ');
            }
        }

        return "Unknown required mod";
    }
}

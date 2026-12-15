using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Win32Packager.App.Services;
using Win32Packager.Core.Common;
using Win32Packager.Core.Library;
using Win32Packager.Core.Publishing;
using Win32Packager.Core.Sources;
using Win32Packager.Core.Updating;

namespace Win32Packager.App.ViewModels;

/// <summary>Everything that happened, filterable, with the log files one click away.</summary>
public sealed partial class ActivityViewModel : PageViewModel
{
    public ActivityViewModel(MainViewModel shell) : base(shell)
    {
        View = CollectionViewSource.GetDefaultView(shell.Activity.Entries);
        View.Filter = Matches;
    }

    public override string Title => "Activity";

    public ICollectionView View { get; }

    [ObservableProperty] private string _filter = string.Empty;
    [ObservableProperty] private bool _problemsOnly;

    partial void OnFilterChanged(string value) => View.Refresh();
    partial void OnProblemsOnlyChanged(bool value) => View.Refresh();

    private bool Matches(object item)
    {
        if (item is not ActivityEntry entry) return false;
        if (ProblemsOnly && entry.Level == LogLevel.Info) return false;
        var term = Filter.Trim();
        return term.Length == 0 || entry.Message.Contains(term, StringComparison.OrdinalIgnoreCase) || entry.Source.Contains(term, StringComparison.OrdinalIgnoreCase);
    }

    public ObservableCollection<Job> History => Shell.Jobs.History;
    public ObservableCollection<Job> Pending => Shell.Jobs.Pending;

    [RelayCommand]
    private void OpenLogs() => MainViewModel.OpenFolder(AppPaths.Logs);

    [RelayCommand]
    private void Copy()
    {
        var text = string.Join(Environment.NewLine, View.Cast<ActivityEntry>().Select(e => $"{e.Time:yyyy-MM-dd HH:mm:ss} {e.LevelText} [{e.Source}] {e.Message}"));
        try { Clipboard.SetText(text); Shell.ShowNotice("The log is on the clipboard."); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    [RelayCommand]
    private void RemoveQueued(Job job) => Shell.Jobs.Stop(job);
}

/// <summary>Settings, the session's GitHub token, connected tenants and the environment check.</summary>
public sealed partial class SettingsViewModel : PageViewModel
{
    public SettingsViewModel(MainViewModel shell) : base(shell)
    {
        var s = shell.Settings;
        OutputPath = s.OutputPath;
        Theme = s.Theme;
        Architecture = s.Architecture;
        Locale = s.Locale ?? string.Empty;
        ClientId = s.ClientId ?? string.Empty;
        DeviceCodeSignIn = s.DeviceCodeSignIn;
        SigningThumbprint = s.SigningCertificateThumbprint ?? string.Empty;
        TimestampServer = s.TimestampServer ?? string.Empty;
        CheckUpdatesOnStart = s.CheckUpdatesOnStart;
        IncludeAppPreviews = AppUpdater.IsPublicEdition ? s.IncludePublicAppPreviews : s.IncludeAppPreviews;
        UseVendorSources = s.UseVendorSources;
        foreach (var entry in Catalogue.Load()) CatalogueEntries.Add(entry);
    }

    public override string Title => "Settings";

    public static IReadOnlyList<string> Themes { get; } = ["light", "dark", "system"];
    public static IReadOnlyList<string> Architectures { get; } = ["x64", "x86", "arm64"];

    [ObservableProperty] private string _outputPath = string.Empty;
    [ObservableProperty] private string _theme = "light";
    [ObservableProperty] private string _architecture = "x64";
    [ObservableProperty] private string _locale = string.Empty;
    [ObservableProperty] private string _clientId = string.Empty;
    [ObservableProperty] private bool _deviceCodeSignIn;
    [ObservableProperty] private string _signingThumbprint = string.Empty;
    [ObservableProperty] private string _timestampServer = string.Empty;
    [ObservableProperty] private bool _checkUpdatesOnStart;
    [ObservableProperty] private bool _useVendorSources = true;

    public ObservableCollection<CatalogueEntry> CatalogueEntries { get; } = [];
    [ObservableProperty] private string _newCatalogueName = string.Empty;
    [ObservableProperty] private string _newCatalogueSource = string.Empty;
    [ObservableProperty] private string _newCatalogueSigner = string.Empty;
    [ObservableProperty] private string _newCataloguePattern = string.Empty;
    [ObservableProperty] private string? _catalogueMessage;

    [RelayCommand]
    private void AddCatalogue()
    {
        var source = NewCatalogueSource.Trim();
        var entry = new CatalogueEntry
        {
            Name = NewCatalogueName.Trim(),
            GitHubRepo = GitHubReleases.IsRepo(source) ? source : null,
            Url = source.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? source : null,
            AssetPattern = NewCataloguePattern.Trim().Length == 0 ? null : NewCataloguePattern.Trim(),
            ExpectedPublisher = NewCatalogueSigner.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
        };
        try
        {
            if (entry.GitHubRepo is null && entry.Url is null) throw new PackagerException("The source is a GitHub repository (owner/name) or an HTTPS download link.");
            entry.Validate();
            var existing = CatalogueEntries.FirstOrDefault(e => Names.Key(e.Name) == Names.Key(entry.Name));
            if (existing is not null) CatalogueEntries.Remove(existing);
            CatalogueEntries.Add(entry);
            Catalogue.Save(CatalogueEntries);
            NewCatalogueName = NewCatalogueSource = NewCatalogueSigner = NewCataloguePattern = string.Empty;
            CatalogueMessage = $"{entry.Name} added. Building '{entry.Name}' now includes {entry.SourceText}.";
        }
        catch (Exception ex) when (ex is PackagerException or IOException or UnauthorizedAccessException)
        {
            CatalogueMessage = ex.Message;
        }
    }

    [RelayCommand]
    private void RemoveCatalogue(CatalogueEntry entry)
    {
        CatalogueEntries.Remove(entry);
        try { Catalogue.Save(CatalogueEntries); CatalogueMessage = $"{entry.Name} removed."; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CatalogueMessage = ex.Message; }
    }
    [ObservableProperty] private bool _checking;
    [ObservableProperty] private string? _savedMessage;

    public ObservableCollection<EnvironmentCheckItem> Checks { get; } = [];
    public ObservableCollection<GraphSession> Sessions => Shell.Sessions;

    public string? GitHubToken
    {
        get => Shell.GitHubToken;
        set { Shell.GitHubToken = string.IsNullOrWhiteSpace(value) ? null : value.Trim(); OnPropertyChanged(); }
    }

    partial void OnThemeChanged(string value)
    {
        ThemeService.Apply(value);
        Shell.Settings.Theme = value;
        Shell.SaveSettings();
    }

    [RelayCommand]
    private void BrowseOutput()
    {
        var dialog = new OpenFolderDialog { Title = "Choose the package library folder", InitialDirectory = Directory.Exists(OutputPath) ? OutputPath : null };
        if (dialog.ShowDialog() == true) OutputPath = dialog.FolderName;
    }

    [RelayCommand]
    private async Task SaveAsync()
    {
        var s = Shell.Settings;
        var folderChanged = !string.Equals(s.OutputPath, OutputPath.Trim(), StringComparison.OrdinalIgnoreCase);
        if (OutputPath.Trim().Length == 0) { SavedMessage = "Choose a package folder."; return; }
        if (ClientId.Trim().Length > 0 && !Guid.TryParse(ClientId.Trim(), out _)) { SavedMessage = "The client ID is a GUID, for example 14d82eec-204b-4c2f-b7e8-296a70dab67e."; return; }
        s.OutputPath = OutputPath.Trim();
        s.Architecture = Architecture;
        s.Locale = Locale.Trim().Length == 0 ? null : Locale.Trim();
        s.ClientId = ClientId.Trim().Length == 0 ? null : ClientId.Trim();
        s.DeviceCodeSignIn = DeviceCodeSignIn;
        s.SigningCertificateThumbprint = SigningThumbprint.Trim().Length == 0 ? null : SigningThumbprint.Replace(" ", string.Empty, StringComparison.Ordinal);
        s.TimestampServer = TimestampServer.Trim().Length == 0 ? null : TimestampServer.Trim();
        s.CheckUpdatesOnStart = CheckUpdatesOnStart;
        s.UseVendorSources = UseVendorSources;
        Shell.SaveSettings();
        SavedMessage = Files.IsSyncedFolder(s.OutputPath)
            ? "Saved. The package folder is synced by OneDrive or similar, which locks files while they upload; a local folder such as C:\\Packages is more reliable."
            : "Saved.";
        if (folderChanged) await Shell.Library.RefreshAsync();
    }

    [RelayCommand]
    private async Task RunChecksAsync()
    {
        Checking = true;
        Checks.Clear();
        try
        {
            foreach (var item in await Task.Run(() => EnvironmentCheck.RunAsync(OutputPath))) Checks.Add(item);
        }
        finally
        {
            Checking = false;
        }
    }

    [RelayCommand]
    private async Task DisconnectAsync(GraphSession session)
    {
        try { await Shell.DisconnectAsync(session); }
        catch (Exception ex) { Shell.ShowNotice(FriendlyError.Explain(ex), error: true); }
    }

    [RelayCommand]
    private void ForgetTenant(RecentTenant tenant)
    {
        Shell.Settings.RecentTenants.Remove(tenant);
        Shell.SaveSettings();
        OnPropertyChanged(nameof(RecentTenants));
    }

    public string InstalledAppVersion => AppInfo.Version;
    public string UpdateChannelLabel => AppUpdater.ChannelLabel;

    [ObservableProperty] private bool _includeAppPreviews;
    [ObservableProperty] private string _appUpdateStatus = AppUpdater.ChannelHint;

    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(InstallAppReleaseCommand))]
    private bool _appUpdateBusy;
    private AppRelease? _offeredRelease;
    public bool CanInstallAppUpdate => _offeredRelease is not null && !AppUpdateBusy;

    partial void OnIncludeAppPreviewsChanged(bool value)
    {
        var settings = Shell.Settings;
        if ((AppUpdater.IsPublicEdition ? settings.IncludePublicAppPreviews : settings.IncludeAppPreviews) == value) return;
        if (AppUpdater.IsPublicEdition) settings.IncludePublicAppPreviews = value;
        else settings.IncludeAppPreviews = value;
        Shell.SaveSettings();
        _offeredRelease = null;
        NotifyUpdateActions();
    }

    private void NotifyUpdateActions()
    {
        OnPropertyChanged(nameof(CanInstallAppUpdate));
        InstallAppReleaseCommand.NotifyCanExecuteChanged();
    }

    private bool CanInstallRelease() => CanInstallAppUpdate;

    [RelayCommand]
    private async Task CheckForAppReleaseAsync(CancellationToken token)
    {
        if (AppUpdateBusy) return;
        AppUpdateBusy = true;
        var includePreviews = IncludeAppPreviews;
        _offeredRelease = null;
        AppUpdateStatus = "Checking for DeployHarbour releases…";
        NotifyUpdateActions();
        try
        {
            var found = await AppUpdater.CheckAsync(includePreviews, token);
            if (includePreviews != IncludeAppPreviews)
            {
                AppUpdateStatus = "Update channel changed. Check again to use the new setting.";
                return;
            }
            _offeredRelease = found;
            AppUpdateStatus = found is null ? "No newer release is available on this channel."
                : $"DeployHarbour {found.Version} is ready to download{(found.IsPreview ? " (preview)" : string.Empty)}.";
        }
        catch (OperationCanceledException) { AppUpdateStatus = "Update check cancelled."; }
        catch (Exception ex) { AppUpdateStatus = FriendlyError.Explain(ex); }
        finally { AppUpdateBusy = false; NotifyUpdateActions(); }
    }

    [RelayCommand(CanExecute = nameof(CanInstallRelease))]
    private async Task InstallAppReleaseAsync(CancellationToken token)
    {
        if (_offeredRelease is not { } release || (release.IsPreview && !IncludeAppPreviews)) return;
        if (Shell.Jobs.IsBusy || Shell.Jobs.PendingCount > 0)
        {
            AppUpdateStatus = "Wait for all DeployHarbour jobs to finish before installing an update.";
            return;
        }
        AppUpdateBusy = true;
        PreparedAppUpdate? update = null;
        try
        {
            AppUpdateStatus = $"Downloading and verifying DeployHarbour {release.Version}…";
            update = await AppUpdater.DownloadAsync(release, token);
            var confirmed = await Shell.ConfirmAsync($"Install DeployHarbour {release.Version}?",
                "DeployHarbour will close and reopen. Your packages and settings stay where they are.",
                "Install and restart", danger: !update.IsSigned,
                detail: update.IsSigned ? "SHA-256 and the Windows digital signature were verified."
                    : "This preview is unsigned. Its SHA-256 matches the GitHub release, but there is no Windows digital signature.");
            if (!confirmed)
            {
                AppUpdateStatus = "Installation cancelled. The current version is unchanged.";
                return;
            }
            if (Shell.Jobs.IsBusy || Shell.Jobs.PendingCount > 0)
            {
                AppUpdateStatus = "A job started while downloading. Wait for it to finish and try again.";
                return;
            }
            if (release.IsPreview && !IncludeAppPreviews)
            {
                AppUpdateStatus = "Preview updates are no longer enabled.";
                return;
            }
            AppUpdater.BeginApply(update, release);
            update = null; // The helper now owns the staged files.
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException) { AppUpdateStatus = "Update download cancelled."; }
        catch (Exception ex) { AppUpdateStatus = FriendlyError.Explain(ex); }
        finally { update?.Dispose(); AppUpdateBusy = false; NotifyUpdateActions(); }
    }

    public IReadOnlyList<RecentTenant> RecentTenants => Shell.Settings.RecentTenants.ToList();
}

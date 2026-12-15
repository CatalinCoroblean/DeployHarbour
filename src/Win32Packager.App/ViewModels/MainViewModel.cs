using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Win32Packager.App.Services;
using Win32Packager.Core.Common;
using Win32Packager.Core.Library;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Publishing;

namespace Win32Packager.App.ViewModels;

public abstract partial class PageViewModel(MainViewModel shell) : ObservableObject
{
    protected MainViewModel Shell { get; } = shell;
    public abstract string Title { get; }
    public virtual void OnShown() { }
}

/// <summary>The window: navigation, the job queue, connected tenants, the dialog host and shared settings.</summary>
public sealed partial class MainViewModel : ObservableObject
{
    public MainViewModel(Settings settings)
    {
        Settings = settings;
        Activity = new ActivityLog();
        Jobs = new JobQueue(Activity);
        Home = new HomeViewModel(this);
        NewPackage = new NewPackageViewModel(this);
        Batch = new BatchViewModel(this);
        Library = new LibraryViewModel(this);
        ActivityPage = new ActivityViewModel(this);
        SettingsPage = new SettingsViewModel(this);
        CurrentPage = Home;
    }

    public Settings Settings { get; }
    public ActivityLog Activity { get; }
    public JobQueue Jobs { get; }

    public HomeViewModel Home { get; }
    public NewPackageViewModel NewPackage { get; }
    public BatchViewModel Batch { get; }
    public LibraryViewModel Library { get; }
    public ActivityViewModel ActivityPage { get; }
    public SettingsViewModel SettingsPage { get; }

    public string Version => AppInfo.Version;

    /// <summary>Session only, never saved: a copied profile must not carry a credential.</summary>
    [ObservableProperty] private string? _gitHubToken;

    [ObservableProperty] private PageViewModel _currentPage = null!;
    [ObservableProperty] private DialogViewModel? _dialog;
    [ObservableProperty] private string? _notice;
    [ObservableProperty] private bool _noticeIsError;

    public ObservableCollection<GraphSession> Sessions { get; } = [];

    public string TenantSummary => Sessions.Count switch
    {
        0 => "No tenant connected",
        1 => Sessions[0].TenantName,
        _ => Text.Count(Sessions.Count, "tenant") + " connected",
    };

    partial void OnCurrentPageChanged(PageViewModel value) => value.OnShown();

    [RelayCommand]
    private void Navigate(PageViewModel page)
    {
        if (Dialog is null) CurrentPage = page;
    }

    public async Task StartAsync()
    {
        Activity.Add(LogLevel.Info, $"{AppInfo.Name} {AppInfo.Version} started on {Environment.MachineName}. Packages: {Settings.OutputPath}");
        await Library.RefreshAsync();
        Home.Refresh();
        if (Settings.CheckUpdatesOnStart) Home.CheckUpdatesCommand.Execute(null);
    }

    // ---- Notices and dialogs -------------------------------------------------------------------------

    public void ShowNotice(string message, bool error = false)
    {
        NoticeIsError = error;
        Notice = message;
    }

    [RelayCommand]
    private void DismissNotice() => Notice = null;

    public async Task<object?> ShowDialogAsync(DialogViewModel dialog)
    {
        // One dialog at a time: a second one waits for the first.
        while (Dialog is not null) await Dialog.Result;
        Dialog = dialog;
        try { return await dialog.Result; }
        finally { if (ReferenceEquals(Dialog, dialog)) Dialog = null; }
    }

    public async Task<bool> ConfirmAsync(string title, string message, string confirmText = "OK", bool danger = false, string? detail = null)
        => await ShowDialogAsync(new ConfirmDialog(title, message, confirmText, "Cancel", danger, detail)) is true;

    public Task AlertAsync(string title, string message) => ShowDialogAsync(new ConfirmDialog(title, message, "OK", null));

    // ---- Tenants -------------------------------------------------------------------------------------

    public GraphAuth Auth => new(Settings.ClientId);

    public async Task<GraphSession> ConnectAsync(string tenant, CancellationToken cancellationToken = default)
    {
        DeviceCodeDialog? codeDialog = null;
        var session = await Auth.SignInAsync(tenant, Settings.DeviceCodeSignIn, message =>
        {
            Ui.Post(() =>
            {
                codeDialog = new DeviceCodeDialog(message);
                _ = ShowDialogAsync(codeDialog);
            });
            return Task.CompletedTask;
        }, cancellationToken);
        Ui.Post(() =>
        {
            codeDialog?.Dismiss();
            var existing = Sessions.FirstOrDefault(s => s.TenantId == session.TenantId);
            if (existing is not null) Sessions.Remove(existing);
            Sessions.Add(session);
            Settings.RememberTenant(tenant, session.TenantId, session.TenantName, session.Account);
            SaveSettings();
            OnPropertyChanged(nameof(TenantSummary));
        });
        Activity.Add(LogLevel.Info, $"Connected to {session.TenantName} as {session.Account}");
        return session;
    }

    public async Task DisconnectAsync(GraphSession session)
    {
        Sessions.Remove(session);
        OnPropertyChanged(nameof(TenantSummary));
        var recent = Settings.RecentTenants.FirstOrDefault(t => t.TenantId == session.TenantId);
        await Auth.SignOutAsync(recent?.Tenant ?? session.TenantId);
        Activity.Add(LogLevel.Info, $"Disconnected from {session.TenantName}");
    }

    public void SaveSettings()
    {
        try { Settings.Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { ShowNotice("Settings could not be saved: " + ex.Message, error: true); }
    }

    // ---- Shared actions -----------------------------------------------------------------------------

    public static void OpenFolder(string path)
    {
        if (Directory.Exists(path)) Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
    }

    [RelayCommand]
    private void StopCurrent()
    {
        if (Jobs.Current is { } job) Jobs.Stop(job);
    }

    [RelayCommand]
    private void ClearQueue() => Jobs.ClearPending();

    /// <summary>Queues a build and, when it succeeds, refreshes the library and shows the result.</summary>
    public Job QueueBuild(BuildRequest request, string label, Action<BuildResult>? done = null)
    {
        var pinKey = Settings.PinKey(request);
        if (request.ExpectedPublisher.Count == 0 && Settings.SignerPins.TryGetValue(pinKey, out var pins)) request.ExpectedPublisher = [.. pins];
        request.GitHubToken ??= GitHubToken;
        request.UseVendorSources = Settings.UseVendorSources;
        return Jobs.Enqueue(request.Kind == BuildSourceKind.Auto ? $"Build {label} (newest stable)" : $"Build {label}", async context =>
        {
            BuildResult result;
            try
            {
                result = await new PackageBuilder(context).BuildAsync(request, context.Token);
            }
            catch (UnsignedInstallerException ex) when (ex.HashVerified)
            {
                var retry = await Ui.RunAsync(() => ConfirmAsync("The installer is not signed", ex.Message, "Build without signature", detail: "The hash of the download matches the published source. The VM test still has to pass before publishing."));
                if (!retry) throw;
                var again = request.Clone();
                again.AllowUnsigned = true;
                result = await new PackageBuilder(context).BuildAsync(again, context.Token);
            }
            catch (BuildExistsException ex)
            {
                var replace = await Ui.RunAsync(() => ConfirmAsync("Already built", ex.Message, "Replace it"));
                if (!replace) { context.Info("Kept the existing build."); return; }
                var again = request.Clone();
                again.Force = true;
                result = await new PackageBuilder(context).BuildAsync(again, context.Token);
            }
            catch (SwitchesNeededException ex) when (ex.SuggestInstall is not null)
            {
                var useSuggested = await Ui.RunAsync(() => ConfirmAsync("Silent switches needed", ex.Message, "Use the suggested switches", detail: $"Install: {ex.SuggestInstall}   Uninstall: {ex.SuggestUninstall}. The VM test confirms them before publishing."));
                if (!useSuggested) throw;
                var again = request.Clone();
                again.InstallArgs = ex.SuggestInstall;
                again.UninstallArgs ??= ex.SuggestUninstall;
                result = await new PackageBuilder(context).BuildAsync(again, context.Token);
            }
            if (result.Record.Source.Signature is { IsValid: true, CommonName: { Length: > 0 } signer} && !Settings.SignerPins.ContainsKey(pinKey))
            {
                Ui.Post(() => { Settings.SignerPins[pinKey] = [signer]; SaveSettings(); });
                context.Info($"Pinned the signer '{signer}' for future builds of this app.");
            }
            context.Progress($"Built {result.DisplayName} {result.Version}", 1);
            await Ui.RunAsync(async () =>
            {
                await Library.RefreshAsync(result.Path);
                Home.Refresh();
                done?.Invoke(result);
                if (Dependencies.Unbuilt(result.Record).Count > 0) await QueueDependencyBuildsAsync(result.Record);
            });
        });
    }

    // ---- Dependencies --------------------------------------------------------------------------------

    /// <summary>Dependency builds already queued, so a second request does not queue the same runtime twice.</summary>
    private readonly HashSet<string> _dependencyBuilds = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gives every unbuilt dependency of a package a built package: a matching build already in the library, else a
    /// new build from WinGet. Each finished build is linked to the package in its App.json.
    /// </summary>
    public async Task QueueDependencyBuildsAsync(PackageRecord record, bool retry = false)
    {
        var owner = PackageRecord.Load(record.Folder);
        var linked = false;
        foreach (var dependency in Dependencies.Unbuilt(owner))
        {
            if (Dependencies.FindInLibrary(Library.Records, dependency) is { } existing)
            {
                dependency.PackageFolder = existing.Folder;
                linked = true;
                Activity.Add(LogLevel.Info, $"{owner.DisplayName} uses {existing.DisplayName} {existing.DisplayVersion} from the library for {dependency.Label}.", "Dependencies");
                continue;
            }
            if (dependency.WinGetId is null)
            {
                ShowNotice($"{owner.DisplayName} needs {dependency.Label}. Build it from New package; it is linked when its build is in the library.", error: true);
                continue;
            }
            if (retry) _dependencyBuilds.Remove(dependency.Key);
            if (!_dependencyBuilds.Add(dependency.Key)) continue;
            var request = new BuildRequest
            {
                Kind = BuildSourceKind.WinGet,
                PackageId = dependency.WinGetId,
                Architecture = dependency.Architecture,
                ArchitectureExplicit = true,
                Scope = "machine",
                OutputPath = Settings.OutputPath,
                SigningCertificateThumbprint = Settings.SigningCertificateThumbprint,
                TimestampServer = Settings.TimestampServer,
            };
            var ownerFolder = owner.Folder;
            var key = dependency.Key;
            QueueBuild(request, $"{dependency.Name} for {owner.DisplayName}", result => LinkDependency(ownerFolder, key, result.Path));
            Activity.Add(LogLevel.Info, $"Queued a build of {dependency.Label}, needed by {owner.DisplayName}.", "Dependencies");
        }
        if (linked)
        {
            owner.Save();
            await Library.RefreshAsync(owner.Folder);
        }
    }

    private void LinkDependency(string ownerFolder, string key, string packageFolder)
    {
        _dependencyBuilds.Remove(key);
        try
        {
            var owner = PackageRecord.Load(ownerFolder);
            var dependency = owner.DependsOn.FirstOrDefault(d => d.Key == key);
            if (dependency is null) return;
            dependency.PackageFolder = packageFolder;
            owner.Save();
            Activity.Add(LogLevel.Info, $"{owner.DisplayName} now depends on the package in {packageFolder}. Revert the VM and run its VM test: the dependency is installed first.", "Dependencies");
            _ = Library.RefreshAsync(ownerFolder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PackagerException or System.Text.Json.JsonException)
        {
            ShowNotice($"The dependency was built but could not be linked: {ex.Message}", error: true);
        }
    }
}

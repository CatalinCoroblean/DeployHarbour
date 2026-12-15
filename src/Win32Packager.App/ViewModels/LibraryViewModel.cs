using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Win32Packager.App.Services;
using Win32Packager.Core.Common;
using Win32Packager.Core.Library;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Testing;

namespace Win32Packager.App.ViewModels;

/// <summary>One package in the library list, with what the user needs to see at a glance.</summary>
public sealed partial class PackageRow : ObservableObject
{
    public PackageRow(PackageRecord record)
    {
        Record = record;
        Icon = LoadIcon(record);
    }

    public PackageRecord Record { get; private set; }
    public ImageSource? Icon { get; private set; }
    public bool HasIcon => Icon is not null;
    public string Initial => Record.DisplayName.Length > 0 ? char.ToUpperInvariant(Record.DisplayName[0]).ToString() : "?";
    public string Name => Record.DisplayName;
    public string Version => Record.DisplayVersion;
    public string Publisher => Record.Publisher;
    public string SourceText => Record.Source.Type switch
    {
        "winget" => "WinGet",
        "chocolatey" => "Chocolatey",
        "evergreen" => "Vendor",
        "github" => "GitHub",
        "url" => "Download link",
        _ => "File",
    };
    public bool Validated => Record.IsValidated;
    public bool TestFailed => Record.Validation is { Passed: false };
    public int TenantCount => Record.AllPublications.Select(p => p.TenantId).Distinct(StringComparer.OrdinalIgnoreCase).Count();
    public bool Published => TenantCount > 0;
    public string PublishedText => TenantCount == 1 ? "Published" : $"Published to {TenantCount}";
    public string StatusText => Validated ? "Validated" : TestFailed ? "Test failed" : Record.Detection.Status == "Guessed" ? "Needs VM test" : "Not tested";
    public string BuiltText => DateTimeOffset.TryParse(Record.Build.BuiltAtUtc, out var built) ? "Built " + Text.RelativeTime(built) : string.Empty;

    [ObservableProperty] private string? _updateVersion;
    [ObservableProperty] private bool _isSelected;
    public bool HasUpdate => UpdateVersion is not null;
    /// <summary>A dependency is listed but not built yet, so the package cannot be tested or published.</summary>
    public bool NeedsDependencies => Dependencies.Unbuilt(Record).Count > 0;
    partial void OnUpdateVersionChanged(string? value) => OnPropertyChanged(nameof(HasUpdate));

    public void Reload()
    {
        Record = PackageRecord.Load(Record.Folder);
        Icon = LoadIcon(Record);
        OnPropertyChanged(string.Empty);
    }

    private static BitmapImage? LoadIcon(PackageRecord record)
    {
        if (string.IsNullOrEmpty(record.LogoFile)) return null;
        var path = Path.Combine(record.Folder, record.LogoFile);
        if (!File.Exists(path)) return null;
        try
        {
            // Loaded into memory, so the file is not locked and the folder can be deleted.
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
            image.DecodePixelWidth = 64;
            image.UriSource = new Uri(path);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or System.Runtime.InteropServices.COMException or ArgumentException)
        {
            return null;
        }
    }
}

public sealed record DetailLine(string Label, string Value);

public sealed partial class LibraryViewModel(MainViewModel shell) : PageViewModel(shell)
{
    public override string Title => "Library";

    private readonly Dictionary<string, string> _updates = new(StringComparer.OrdinalIgnoreCase);

    public List<PackageRecord> Records { get; private set; } = [];
    public ObservableCollection<PackageRow> Rows { get; } = [];
    public ObservableCollection<DetailLine> Details { get; } = [];
    public ObservableCollection<PublishInfo> SelectedPublications { get; } = [];
    public ObservableCollection<TestStep> SelectedSteps { get; } = [];

    [ObservableProperty] private string _filter = string.Empty;
    [ObservableProperty] private string _view = "all";
    [ObservableProperty] private PackageRow? _selected;
    [ObservableProperty] private string? _loadMessage;

    public int SelectedCount => Rows.Count(r => r.IsSelected);
    public bool HasSelection => Selected is not null;

    partial void OnFilterChanged(string value) => ApplyFilter();
    partial void OnViewChanged(string value) => ApplyFilter();

    partial void OnSelectedChanged(PackageRow? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        Details.Clear();
        SelectedPublications.Clear();
        SelectedSteps.Clear();
        if (value is null) return;
        var r = value.Record;
        Details.Add(new DetailLine("Install", r.InstallCommandLine));
        Details.Add(new DetailLine("Uninstall", r.UninstallCommandLine));
        Details.Add(new DetailLine("Runs as", r.InstallContext == "user" ? "User (per-user install)" : "System"));
        Details.Add(new DetailLine("Detection", r.Detection.Type == "msiProductCode"
            ? $"MSI product code {r.Detection.ProductCode}"
            : $"Apps and Features entry '{r.Detection.DisplayNamePattern}' version {r.Detection.MinimumVersion} or later ({r.Detection.Status.ToLowerInvariant()}; {r.Detection.Source})"));
        Details.Add(new DetailLine("Source", r.Source.Type switch
        {
            "winget" => $"WinGet {r.Source.WingetId} {r.Source.WingetVersion}, SHA-256 verified against the manifest",
            "chocolatey" => $"Chocolatey {r.Source.ChocolateyId} {r.Source.ChocolateyVersion}. {r.Source.Integrity}",
            "evergreen" or "github" or "url" => $"{r.Source.VendorOrigin} {r.Source.VendorVersion}: {r.Source.Url}. {r.Source.Integrity}",
            _ => $"File {r.Source.OriginalPath}",
        }));
        if (r.Source.Compared is { Length: > 0 } compared) Details.Add(new DetailLine("Compared", compared));
        Details.Add(new DetailLine("Signer", r.Source.Signature is { IsValid: true } s ? $"{s.CommonName}{(r.Source.PublisherPinned ? " (pinned)" : string.Empty)}" : $"Not signed ({r.Source.Signature?.Status})"));
        Details.Add(new DetailLine("Technology", $"{r.Source.Technology}, {r.Architecture}"));
        foreach (var dependency in r.DependsOn)
        {
            var built = Dependencies.Resolve(r, dependency);
            Details.Add(new DetailLine("Needs", $"{dependency.Label}: " +
                (built is null ? "not built yet" : $"{built.DisplayName} {built.DisplayVersion}{(built.IsValidated ? string.Empty : ", not tested")}") + $". {dependency.Reason}."));
        }
        Details.Add(new DetailLine("Folder", r.Folder));
        foreach (var publication in r.AllPublications.Reverse()) SelectedPublications.Add(publication);
        foreach (var step in r.Validation?.Steps ?? []) SelectedSteps.Add(step);
    }

    public async Task RefreshAsync(string? select = null)
    {
        var root = Shell.Settings.OutputPath;
        var warnings = new List<string>();
        Records = await Task.Run(() => new PackageLibrary(root).Load(warnings.Add).ToList());
        var previous = select ?? Selected?.Record.Folder;
        Rows.Clear();
        foreach (var record in Records)
        {
            var row = new PackageRow(record);
            if (_updates.TryGetValue(PackageLibrary.AppKey(record), out var latest) && Text.CompareVersions(latest, record.DisplayVersion) > 0) row.UpdateVersion = latest;
            Rows.Add(row);
        }
        foreach (var warning in warnings) Shell.Activity.Add(LogLevel.Warn, warning, "Library");
        LoadMessage = Records.Count == 0 ? $"No packages in {root} yet. Build one from Home or New package." : null;
        ApplyFilter();
        if (previous is not null) Select(previous);
    }

    public void Select(string folder)
    {
        Selected = Rows.FirstOrDefault(r => r.Record.Folder.Equals(Path.GetFullPath(folder), StringComparison.OrdinalIgnoreCase));
    }

    public void ApplyUpdates(IEnumerable<UpdateInfo> updates)
    {
        _updates.Clear();
        foreach (var update in updates.Where(u => u.UpdateAvailable && u.LatestVersion is not null)) _updates[PackageLibrary.AppKey(update.Record)] = update.LatestVersion!;
        foreach (var row in Rows)
            row.UpdateVersion = _updates.TryGetValue(PackageLibrary.AppKey(row.Record), out var latest) && Text.CompareVersions(latest, row.Version) > 0 ? latest : null;
    }

    public ObservableCollection<PackageRow> Visible { get; } = [];

    private void ApplyFilter()
    {
        var term = Filter.Trim();
        Visible.Clear();
        foreach (var row in Rows)
        {
            if (term.Length > 0 && !row.Name.Contains(term, StringComparison.OrdinalIgnoreCase) && !row.Publisher.Contains(term, StringComparison.OrdinalIgnoreCase)
                && !(row.Record.Source.WingetId ?? string.Empty).Contains(term, StringComparison.OrdinalIgnoreCase)) continue;
            var keep = View switch
            {
                "untested" => !row.Validated,
                "unpublished" => !row.Published,
                "updates" => row.HasUpdate,
                _ => true,
            };
            if (keep) Visible.Add(row);
        }
    }

    [RelayCommand]
    private Task RefreshListAsync() => RefreshAsync();

    [RelayCommand]
    private void SetView(string view) => View = view;

    [RelayCommand]
    private void OpenFolder(PackageRow? row)
    {
        if ((row ?? Selected) is { } target) MainViewModel.OpenFolder(target.Record.Folder);
    }

    [RelayCommand]
    private void OpenLibraryFolder() => MainViewModel.OpenFolder(Shell.Settings.OutputPath);

    [RelayCommand]
    private async Task TestAsync()
    {
        if (Selected is not { } row) return;
        var record = row.Record;
        var ok = await Shell.ConfirmAsync("Test on this machine?",
            $"This installs {record.DisplayName} {record.DisplayVersion}, checks detection, uninstalls it and checks again, on {Environment.MachineName}. Run it only on a disposable VM.",
            "Install and test", danger: true,
            detail: record.InstallContext == "user" ? "User-context app: Intune installs it as the signed-in user." : PackageTester.IsAdministrator() ? null : "System-context app: Win32Packager must run as administrator.");
        if (!ok) return;
        Shell.Jobs.Enqueue($"VM test {record.DisplayName} {record.DisplayVersion}", async context =>
        {
            var result = await new PackageTester(context).TestAsync(record, new TestOptions(), context.Token);
            if (result.Passed) context.Progress("The VM test passed", 1);
            else context.Error("The VM test failed: " + result.Steps.LastOrDefault()?.Result);
            await Ui.RunAsync(async () =>
            {
                row.Reload();
                OnSelectedChanged(row);
                Shell.Home.Refresh();
                // The test may have found a runtime the app needs: build it now, ready for the next test.
                if (row.NeedsDependencies) await Shell.QueueDependencyBuildsAsync(row.Record);
                else await RefreshAsync(row.Record.Folder);
            });
        });
    }

    [RelayCommand]
    private async Task PublishAsync()
    {
        var targets = Rows.Where(r => r.IsSelected).ToList();
        if (targets.Count == 0 && Selected is { } single) targets.Add(single);
        if (targets.Count == 0) return;
        var dialog = new PublishDialogViewModel(Shell, targets.Select(t => t.Record).ToList());
        if (await Shell.ShowDialogAsync(dialog) is not PublishPlan plan) return;
        foreach (var job in plan.Jobs)
        {
            var record = job.Package;
            var session = job.Tenant;
            var options = plan.OptionsFor(job);
            Shell.Jobs.Enqueue($"Publish {record.DisplayName} {record.DisplayVersion} to {session.TenantName}", async context =>
            {
                await new Core.Publishing.IntunePublisher(session, context).PublishAsync(record, options, context.Token);
                context.Progress($"Published to {session.TenantName}", 1);
                Ui.Post(() =>
                {
                    var row = Rows.FirstOrDefault(r => r.Record.Folder == record.Folder);
                    row?.Reload();
                    if (row is not null && ReferenceEquals(row, Selected)) OnSelectedChanged(row);
                    Shell.Home.Refresh();
                });
            });
        }
        Shell.ShowNotice($"{Text.Count(plan.Jobs.Count, "publish job")} queued.");
    }

    public void QueueUpdate(PackageRecord record, string? version)
    {
        var request = PackageLibrary.RebuildRequest(record, Shell.Settings.OutputPath, Shell.GitHubToken);
        request.SigningCertificateThumbprint = Shell.Settings.SigningCertificateThumbprint;
        request.TimestampServer = Shell.Settings.TimestampServer;
        Shell.QueueBuild(request, $"{record.DisplayName} {version ?? "latest"} (update)");
        Shell.ShowNotice($"Building {record.DisplayName} {version}. The new build goes beside the old one; test it, then publish with supersedence.");
    }

    [RelayCommand]
    private async Task BuildDependenciesAsync()
    {
        if (Selected is { } row) await Shell.QueueDependencyBuildsAsync(row.Record, retry: true);
    }

    [RelayCommand]
    private void BuildUpdate()
    {
        if (Selected is { HasUpdate: true } row) QueueUpdate(row.Record, row.UpdateVersion);
    }

    [RelayCommand]
    private void Rebuild()
    {
        if (Selected is not { } row) return;
        if (!PackageLibrary.HasUpdateSource(row.Record)) { Shell.ShowNotice("Packages built from a file are rebuilt from New package with the new installer file."); return; }
        var request = PackageLibrary.RebuildRequest(row.Record, Shell.Settings.OutputPath, Shell.GitHubToken);
        // The same version again where the source keeps old versions; vendor links always serve the newest.
        if (row.Record.Source.Type == "winget") { request.Kind = BuildSourceKind.WinGet; request.PackageId = row.Record.Source.WingetId; request.Version = row.Record.Source.WingetVersion; }
        else if (row.Record.Source.Type == "chocolatey") { request.Kind = BuildSourceKind.Chocolatey; request.PackageId = row.Record.Source.ChocolateyId; request.Version = row.Record.Source.ChocolateyVersion; }
        request.Force = true;
        Shell.QueueBuild(request, $"{row.Name} {row.Version} (rebuild)");
    }

    [RelayCommand]
    private async Task DeleteAsync()
    {
        var targets = Rows.Where(r => r.IsSelected).ToList();
        if (targets.Count == 0 && Selected is { } single) targets.Add(single);
        if (targets.Count == 0) return;
        var names = string.Join(", ", targets.Take(5).Select(t => $"{t.Name} {t.Version}")) + (targets.Count > 5 ? $" and {targets.Count - 5} more" : string.Empty);
        if (!await Shell.ConfirmAsync($"Delete {Text.Count(targets.Count, "package")}?", $"{names} will be deleted from {Shell.Settings.OutputPath}. Apps already in Intune are not affected.", "Delete", danger: true)) return;
        foreach (var target in targets)
        {
            try { PackageLibrary.Delete(target.Record); }
            catch (Exception ex) { Shell.ShowNotice(FriendlyError.Explain(ex), error: true); }
        }
        Selected = null;
        await RefreshAsync();
        Shell.Home.Refresh();
    }

    [RelayCommand]
    private void CopyAppId(PublishInfo publication)
    {
        try { Clipboard.SetText(publication.AppId); Shell.ShowNotice("App ID copied."); }
        catch (System.Runtime.InteropServices.COMException) { }
    }

    [RelayCommand]
    private void SelectAll()
    {
        var all = Visible.All(r => r.IsSelected);
        foreach (var row in Visible) row.IsSelected = !all;
        OnPropertyChanged(nameof(SelectedCount));
    }

    public void SelectionChanged() => OnPropertyChanged(nameof(SelectedCount));
}

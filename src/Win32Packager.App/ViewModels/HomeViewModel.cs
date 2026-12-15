using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Win32Packager.App.Services;
using Win32Packager.Core.Common;
using Win32Packager.Core.Library;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Sources;

namespace Win32Packager.App.ViewModels;

public sealed partial class SearchRow(AppMatch match, bool best) : ObservableObject
{
    public AppMatch Match { get; } = match;
    public bool IsBest { get; } = best;
    public string Name => Match.Name;
    public string Id => Match.Id;
    public string Version => string.IsNullOrEmpty(Match.Version) ? "latest" : Match.Version;
    public string Source => Match.SourceLabel;
    public string Initial => Name.Length > 0 ? char.ToUpperInvariant(Name[0]).ToString() : "?";
}

public sealed record StatTile(string Label, string Value, string Caption);

/// <summary>
/// Home: type a name, get a package. Search runs on Enter or the Search button, never on each keystroke,
/// so the field never moves or re-lays out while typing.
/// </summary>
public sealed partial class HomeViewModel(MainViewModel shell) : PageViewModel(shell)
{
    public override string Title => "Home";

    public string Greeting => Text.Greeting(DateTime.Now);

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SearchCommand), nameof(BuildNowCommand))]
    private string _query = string.Empty;

    [ObservableProperty] private bool _searching;
    [ObservableProperty] private string? _searchMessage;
    [ObservableProperty] private bool _checkingUpdates;
    [ObservableProperty] private string? _updatesMessage;

    public ObservableCollection<SearchRow> Results { get; } = [];
    public ObservableCollection<StatTile> Stats { get; } = [];
    public ObservableCollection<UpdateInfo> Updates { get; } = [];
    public ObservableCollection<ActivityEntry> Recent { get; } = [];

    public bool HasResults => Results.Count > 0;
    public bool HasUpdates => Updates.Count > 0;

    public override void OnShown()
    {
        OnPropertyChanged(nameof(Greeting));
        Refresh();
    }

    public void Refresh()
    {
        var stats = PackageLibrary.Stats(Shell.Library.Records);
        Stats.Clear();
        Stats.Add(new StatTile("Packages", stats.Packages.ToString("N0"), "built and kept in the library"));
        Stats.Add(new StatTile("Validated", stats.Validated.ToString("N0"), "passed the VM test"));
        Stats.Add(new StatTile("Published", stats.Published.ToString("N0"), "in Intune"));
        Stats.Add(new StatTile("Tenants", stats.Tenants.ToString("N0"), "published to"));
        Recent.Clear();
        foreach (var entry in Shell.Activity.Entries.Reverse().Where(e => e.Message is "Finished" or "Stopped by the user" || e.Level == LogLevel.Error).Take(6))
            Recent.Add(entry);
    }

    private bool CanSearch() => Query.Trim().Length >= 2;

    [RelayCommand(CanExecute = nameof(CanSearch))]
    private async Task SearchAsync()
    {
        var term = Query.Trim();
        Searching = true;
        SearchMessage = $"Searching WinGet and Chocolatey for '{term}'...";
        Results.Clear();
        OnPropertyChanged(nameof(HasResults));
        try
        {
            var useVendors = Shell.Settings.UseVendorSources;
            var token = Shell.GitHubToken;
            var (found, vendor) = await Task.Run(async () =>
            {
                var packages = new AppSearch(token).SearchAsync(term, 30);
                IReadOnlyList<EvergreenApp> vendorApps = [];
                string? vendorProblem = null;
                if (useVendors)
                {
                    try { vendorApps = await new EvergreenSource(token).SearchAsync(term); }
                    catch (PackagerException ex) { vendorProblem = "Evergreen: " + ex.Message; }
                }
                SearchResult result;
                try { result = await packages; }
                catch (PackagerException) when (vendorApps.Count > 0) { result = new SearchResult([], []); }
                return (result, (vendorApps, vendorProblem));
            });
            var matches = found.Matches.Concat(vendor.vendorApps.Select(a => new AppMatch(a.Application.Length > 0 ? a.Application : a.Name, a.Name, string.Empty, AppSource.Evergreen))).ToList();
            AppMatch? best = null;
            try { best = AppSearch.SelectBest(term, matches.Where(m => m.Source != AppSource.Evergreen)); } catch (PackagerException) { }
            best ??= matches.FirstOrDefault(m => m.Source == AppSource.Evergreen && (Names.Key(m.Name) == Names.Key(term) || Names.Key(m.Id) == Names.Key(term)));
            foreach (var match in matches.Take(50)) Results.Add(new SearchRow(match, ReferenceEquals(match, best)));
            var problems = found.Problems.ToList();
            if (vendor.vendorProblem is { } vendorProblem) problems.Add(vendorProblem);
            SearchMessage = matches.Count == 0
                ? $"'{term}' is not in WinGet, Chocolatey or the vendor sources. Add it to the catalogue in Settings, or use New package with the vendor's installer file."
                : Text.Count(matches.Count, "result") + ". Build compares every source and uses the newest stable version." + (problems.Count > 0 ? " " + string.Join(" ", problems) : string.Empty);
        }
        catch (Exception ex)
        {
            SearchMessage = FriendlyError.Explain(ex);
        }
        finally
        {
            Searching = false;
            OnPropertyChanged(nameof(HasResults));
        }
    }

    /// <summary>The whole job from a name: find the app, download, verify, build.</summary>
    [RelayCommand(CanExecute = nameof(CanSearch))]
    private void BuildNow()
    {
        var term = Query.Trim();
        Shell.QueueBuild(NewAutoRequest(term), term);
        Shell.ShowNotice($"Comparing every source for '{term}' and building the newest stable version. Progress is in the bar below; the package appears in the Library.");
    }

    private BuildRequest NewAutoRequest(string appName, AppMatch? match = null) => new()
    {
        Kind = BuildSourceKind.Auto,
        AppName = appName,
        KnownWinGetId = match?.Source == AppSource.WinGet ? match.Id : null,
        KnownChocolateyId = match?.Source == AppSource.Chocolatey ? match.Id : null,
        KnownEvergreenName = match?.Source == AppSource.Evergreen ? match.Id : null,
        OutputPath = Shell.Settings.OutputPath,
        Architecture = Shell.Settings.Architecture,
        Locale = Shell.Settings.Locale,
        SigningCertificateThumbprint = Shell.Settings.SigningCertificateThumbprint,
        TimestampServer = Shell.Settings.TimestampServer,
    };

    private void QueueFor(AppMatch match) => Shell.QueueBuild(NewAutoRequest(match.Name, match), match.Name);

    [RelayCommand]
    private void BuildRow(SearchRow row)
    {
        QueueFor(row.Match);
        Shell.ShowNotice($"Building {row.Name}. Progress is in the bar below.");
    }

    [RelayCommand]
    private void ReviewRow(SearchRow row)
    {
        Shell.NewPackage.LoadFrom(row.Match);
        Shell.CurrentPage = Shell.NewPackage;
    }

    [RelayCommand]
    private void AddRowToBatch(SearchRow row)
    {
        Shell.Batch.Add(row.Match);
        Shell.ShowNotice($"{row.Name} added to the batch.");
    }

    [RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (CheckingUpdates) return;
        CheckingUpdates = true;
        UpdatesMessage = "Checking WinGet and Chocolatey for newer versions...";
        try
        {
            var records = Shell.Library.Records.ToList();
            var token = Shell.GitHubToken;
            var vendors = Shell.Settings.UseVendorSources;
            var results = await Task.Run(() => PackageLibrary.CheckUpdatesAsync(records, token, vendors));
            Updates.Clear();
            foreach (var update in results.Where(u => u.UpdateAvailable)) Updates.Add(update);
            var errors = results.Count(r => r.Error is not null);
            UpdatesMessage = Updates.Count == 0 ? "Every app is on its newest version." : Text.Count(Updates.Count, "update") + " available.";
            if (errors > 0) UpdatesMessage += $" {Text.Count(errors, "app")} could not be checked: {results.First(r => r.Error is not null).Error}";
            Shell.Settings.LastUpdateCheckUtc = DateTime.UtcNow.ToString("o");
            Shell.SaveSettings();
            Shell.Library.ApplyUpdates(results);
        }
        catch (Exception ex)
        {
            UpdatesMessage = FriendlyError.Explain(ex);
        }
        finally
        {
            CheckingUpdates = false;
            OnPropertyChanged(nameof(HasUpdates));
        }
    }

    [RelayCommand]
    private void BuildUpdate(UpdateInfo update) => Shell.Library.QueueUpdate(update.Record, update.LatestVersion);

    [RelayCommand]
    private void BuildAllUpdates()
    {
        foreach (var update in Updates.ToList()) Shell.Library.QueueUpdate(update.Record, update.LatestVersion);
    }
}

using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Win32Packager.App.Services;
using Win32Packager.Core.Common;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Sources;

namespace Win32Packager.App.ViewModels;

public enum BatchKind { Name, WinGet, Chocolatey, GitHub, Link, File }

public sealed partial class BatchItem : ObservableObject
{
    public required BatchKind Kind { get; init; }
    public required string Value { get; init; }
    public string? Label { get; init; }

    public string Display => Label ?? (Kind == BatchKind.File ? Path.GetFileName(Value) : Value);
    public string KindText => Kind switch
    {
        BatchKind.WinGet => "WinGet",
        BatchKind.Chocolatey => "Chocolatey",
        BatchKind.GitHub => "GitHub",
        BatchKind.Link => "Download link",
        BatchKind.File => "File",
        _ => "Newest stable",
    };

    [ObservableProperty] private string _status = "Ready";
    [ObservableProperty] private Job? _job;
}

/// <summary>Many apps at once: names, IDs or files, each built in turn by the job queue.</summary>
public sealed partial class BatchViewModel(MainViewModel shell) : PageViewModel(shell)
{
    public override string Title => "Batch";

    public ObservableCollection<BatchItem> Items { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddTextCommand))]
    private string _input = string.Empty;

    public string CountText => Text.Count(Items.Count, "app");

    private bool CanAddText() => Input.Trim().Length > 0;

    /// <summary>One app per line. 'winget:Id' and 'choco:id' force a source; anything else is a name.</summary>
    [RelayCommand(CanExecute = nameof(CanAddText))]
    private void AddText()
    {
        foreach (var raw in Input.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = raw.Trim('"');
            if (line.Length == 0) continue;
            BatchItem item;
            if (line.StartsWith("winget:", StringComparison.OrdinalIgnoreCase)) item = new BatchItem { Kind = BatchKind.WinGet, Value = line[7..].Trim() };
            else if (line.StartsWith("choco:", StringComparison.OrdinalIgnoreCase)) item = new BatchItem { Kind = BatchKind.Chocolatey, Value = line[6..].Trim() };
            else if (line.StartsWith("github:", StringComparison.OrdinalIgnoreCase) && GitHubReleases.IsRepo(line[7..].Trim())) item = new BatchItem { Kind = BatchKind.GitHub, Value = line[7..].Trim() };
            else if (Uri.TryCreate(line, UriKind.Absolute, out var link) && link.Scheme == Uri.UriSchemeHttps) item = new BatchItem { Kind = BatchKind.Link, Value = line };
            else if (File.Exists(line)) item = new BatchItem { Kind = BatchKind.File, Value = line };
            else item = new BatchItem { Kind = BatchKind.Name, Value = line };
            if (Items.Any(i => i.Kind == item.Kind && i.Value.Equals(item.Value, StringComparison.OrdinalIgnoreCase))) continue;
            Items.Add(item);
        }
        Input = string.Empty;
        OnPropertyChanged(nameof(CountText));
    }

    public void Add(AppMatch match)
    {
        var kind = match.Source == AppSource.WinGet ? BatchKind.WinGet : BatchKind.Chocolatey;
        if (Items.Any(i => i.Kind == kind && i.Value.Equals(match.Id, StringComparison.OrdinalIgnoreCase))) return;
        Items.Add(new BatchItem { Kind = kind, Value = match.Id, Label = $"{match.Name} ({match.Id})" });
        OnPropertyChanged(nameof(CountText));
    }

    [RelayCommand]
    private void AddFiles()
    {
        var dialog = new OpenFileDialog { Multiselect = true, Filter = "Installers (*.msi;*.exe)|*.msi;*.exe", Title = "Choose installers" };
        if (dialog.ShowDialog() != true) return;
        foreach (var file in dialog.FileNames)
        {
            if (Items.Any(i => i.Kind == BatchKind.File && i.Value.Equals(file, StringComparison.OrdinalIgnoreCase))) continue;
            Items.Add(new BatchItem { Kind = BatchKind.File, Value = file });
        }
        OnPropertyChanged(nameof(CountText));
    }

    [RelayCommand]
    private void Remove(BatchItem item)
    {
        if (item.Job is { IsActive: true } job) Shell.Jobs.Stop(job);
        Items.Remove(item);
        OnPropertyChanged(nameof(CountText));
    }

    [RelayCommand]
    private void Clear()
    {
        foreach (var item in Items.Where(i => i.Job is { IsActive: true })) Shell.Jobs.Stop(item.Job!);
        Items.Clear();
        OnPropertyChanged(nameof(CountText));
    }

    [RelayCommand]
    private void BuildAll()
    {
        foreach (var item in Items.Where(i => i.Job is null || !i.Job.IsActive))
        {
            var settings = Shell.Settings;
            BuildRequest Request(BuildSourceKind kind, string? id, string? file) => new()
            {
                Kind = kind,
                PackageId = id,
                InstallerPath = file,
                OutputPath = settings.OutputPath,
                Architecture = settings.Architecture,
                Locale = settings.Locale,
                SigningCertificateThumbprint = settings.SigningCertificateThumbprint,
                TimestampServer = settings.TimestampServer,
            };
            item.Status = "Queued";
            Action<BuildResult> done = result => item.Status = $"Built {result.DisplayName} {result.Version}";
            switch (item.Kind)
            {
                case BatchKind.File: item.Job = Shell.QueueBuild(Request(BuildSourceKind.Local, null, item.Value), item.Display, done); break;
                case BatchKind.WinGet: item.Job = Shell.QueueBuild(Request(BuildSourceKind.WinGet, item.Value, null), item.Display, done); break;
                case BatchKind.Chocolatey: item.Job = Shell.QueueBuild(Request(BuildSourceKind.Chocolatey, item.Value, null), item.Display, done); break;
                case BatchKind.GitHub:
                {
                    var request = Request(BuildSourceKind.Vendor, item.Value, null);
                    request.KnownGitHubRepo = item.Value;
                    request.AppName = item.Value.Split('/')[1];
                    item.Job = Shell.QueueBuild(request, item.Display, done);
                    break;
                }
                case BatchKind.Link:
                {
                    var request = Request(BuildSourceKind.Vendor, item.Value, null);
                    request.Download = new VendorDownload(item.Value, null, null, new Uri(item.Value).Host, "url", item.Value);
                    item.Job = Shell.QueueBuild(request, item.Display, done);
                    break;
                }
                default:
                {
                    var request = Request(BuildSourceKind.Auto, null, null);
                    request.AppName = item.Value;
                    item.Job = Shell.QueueBuild(request, item.Value, done);
                    break;
                }
            }
        }
        Shell.ShowNotice($"{CountText} queued. They build one after another; failures do not stop the rest.");
    }
}

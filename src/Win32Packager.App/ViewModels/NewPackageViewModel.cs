using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Win32Packager.App.Services;
using Win32Packager.Core.Common;
using Win32Packager.Core.Inspection;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Sources;

namespace Win32Packager.App.ViewModels;

public enum SourceMode { Name, WinGet, Chocolatey, GitHub, Link, File }

/// <summary>One package with every option: from a name, a WinGet or Chocolatey ID, or an installer file.</summary>
public sealed partial class NewPackageViewModel(MainViewModel shell) : PageViewModel(shell)
{
    public override string Title => "New package";

    public static IReadOnlyList<string> Architectures { get; } = ["x64", "x86", "arm64"];
    public static IReadOnlyList<string> Scopes { get; } = ["machine", "user"];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFileMode), nameof(IsIdMode), nameof(SourceHint), nameof(IdentifierLabel))]
    [NotifyCanExecuteChangedFor(nameof(BuildCommand))]
    private SourceMode _mode = SourceMode.Name;

    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(BuildCommand))] private string _identifier = string.Empty;
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(BuildCommand))] private string _installerPath = string.Empty;
    [ObservableProperty] private string _version = string.Empty;
    [ObservableProperty] private string _architecture = "x64";
    [ObservableProperty] private bool _architectureExplicit;
    [ObservableProperty] private string _scope = "machine";
    [ObservableProperty] private string _locale = string.Empty;
    [ObservableProperty] private string _expectedSha256 = string.Empty;

    [ObservableProperty] private string _displayName = string.Empty;
    [ObservableProperty] private string _publisher = string.Empty;
    [ObservableProperty] private string _appVersion = string.Empty;
    [ObservableProperty] private string _description = string.Empty;
    [ObservableProperty] private string _installArgs = string.Empty;
    [ObservableProperty] private string _uninstallArgs = string.Empty;
    [ObservableProperty] private string _detectionDisplayName = string.Empty;
    [ObservableProperty] private string _detectionMinimumVersion = string.Empty;
    [ObservableProperty] private string _expectedPublisher = string.Empty;
    [ObservableProperty] private string _logoPath = string.Empty;
    [ObservableProperty] private bool _noAutoIcon;
    [ObservableProperty] private bool _allowUnsigned;
    [ObservableProperty] private string _additionalFiles = string.Empty;
    [ObservableProperty] private bool _showAdvanced;

    [ObservableProperty] private string? _inspection;
    [ObservableProperty] private bool _inspecting;
    [ObservableProperty] private BuildResult? _lastResult;

    public bool IsFileMode => Mode == SourceMode.File;
    public bool IsIdMode => Mode != SourceMode.File;

    public string SourceHint => Mode switch
    {
        SourceMode.Name => "Type the app name, for example 7-Zip, Zoom or FileZilla. Every source is compared (WinGet, the vendor through Evergreen, GitHub releases, Chocolatey, your catalogue) and the newest stable version is built.",
        SourceMode.WinGet => "The WinGet package ID, for example Mozilla.Firefox. Builds from WinGet only.",
        SourceMode.Chocolatey => "The Chocolatey package ID, for example filezilla. Builds from Chocolatey only.",
        SourceMode.GitHub => "The vendor's GitHub repository, for example notepad-plus-plus/notepad-plus-plus. Builds the latest release (never a pre-release), checked against GitHub's SHA-256.",
        SourceMode.Link => "An HTTPS link on the vendor's own site that serves the installer. There is no published hash, so the installer must be validly signed; enter the pinned publisher under Advanced.",
        _ => "An MSI or EXE from the vendor. Its signature, technology and switches are checked when you choose it.",
    };

    public override void OnShown()
    {
        if (!ArchitectureExplicit) Architecture = Shell.Settings.Architecture;
        if (Locale.Length == 0 && Shell.Settings.Locale is { } locale) Locale = locale;
    }

    public void LoadFrom(AppMatch match)
    {
        Mode = match.Source switch { AppSource.WinGet => SourceMode.WinGet, AppSource.Chocolatey => SourceMode.Chocolatey, _ => SourceMode.Name };
        Identifier = match.Source == AppSource.Evergreen ? match.Name : match.Id;
        Version = string.Empty;
        Inspection = $"{match.Name} from {match.SourceLabel} ({match.Id}), version {(string.IsNullOrEmpty(match.Version) ? "latest" : match.Version)}.";
    }

    [RelayCommand]
    private void SetMode(SourceMode mode) => Mode = mode;

    [RelayCommand]
    private async Task BrowseInstallerAsync()
    {
        var dialog = new OpenFileDialog { Filter = "Installers (*.msi;*.exe)|*.msi;*.exe|All files (*.*)|*.*", Title = "Choose the installer" };
        if (dialog.ShowDialog() != true) return;
        InstallerPath = dialog.FileName;
        await InspectAsync();
    }

    [RelayCommand]
    private void BrowseLogo()
    {
        var dialog = new OpenFileDialog { Filter = "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg", Title = "Choose the app icon" };
        if (dialog.ShowDialog() == true) LogoPath = dialog.FileName;
    }

    [RelayCommand]
    private void BrowseAdditional()
    {
        var dialog = new OpenFileDialog { Multiselect = true, Title = "Files to put beside the installer" };
        if (dialog.ShowDialog() != true) return;
        AdditionalFiles = string.Join(Environment.NewLine, AdditionalFiles.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Concat(dialog.FileNames).Distinct(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Reads what the installer says about itself before building: technology, signer, product details, switches.</summary>
    [RelayCommand]
    private async Task InspectAsync()
    {
        var path = InstallerPath.Trim().Trim('"');
        if (!File.Exists(path)) { Inspection = "The file was not found."; return; }
        Inspecting = true;
        try
        {
            Inspection = await Task.Run(() =>
            {
                var lines = new List<string>();
                var kind = Core.Net.InstallerFile.Detect(path);
                if (kind is not Core.Net.FileKind.Msi and not Core.Net.FileKind.Exe) return $"This is not an MSI or EXE installer (its content looks like '{kind.ToString().ToLowerInvariant()}').";
                var technology = InstallerTechnology.Detect(path);
                var defaults = InstallerTechnology.For(technology);
                lines.Add($"Technology: {technology}" + (defaults.Supported ? $" (silent: {defaults.Install})" : defaults.SuggestInstall is null ? string.Empty : $" (suggested: {defaults.SuggestInstall}; the VM test confirms it)"));
                var signature = Authenticode.Verify(path);
                lines.Add(signature.IsValid ? $"Signed by {signature.CommonName}" : $"Signature: {signature.Status}. {signature.StatusMessage}");
                if (technology == InstallerTechnology.Msi)
                {
                    var msi = MsiDatabase.ReadInfo(path);
                    lines.Add($"{msi.ProductName} {msi.ProductVersion} by {msi.Manufacturer} ({msi.Architecture})");
                    lines.Add($"Product code {msi.ProductCode}");
                }
                else
                {
                    var exe = ExeVersionInfo.Read(path);
                    lines.Add($"{exe.ProductName} {exe.ProductVersion ?? exe.FileVersion} by {exe.CompanyName}");
                    if (!defaults.Supported && InstallArgs.Length == 0 && defaults.SuggestInstall is not null)
                        Ui.Post(() => { InstallArgs = defaults.SuggestInstall; UninstallArgs = defaults.SuggestUninstall ?? string.Empty; ShowAdvanced = true; });
                }
                if (signature.IsValid && ExpectedPublisher.Length == 0 && signature.CommonName is { } cn) Ui.Post(() => ExpectedPublisher = cn);
                return string.Join(Environment.NewLine, lines);
            });
        }
        catch (Exception ex)
        {
            Inspection = FriendlyError.Explain(ex);
        }
        finally
        {
            Inspecting = false;
        }
    }

    private bool CanBuild() => Mode == SourceMode.File ? InstallerPath.Trim().Length > 0 : Identifier.Trim().Length >= 2;

    public string IdentifierLabel => Mode switch
    {
        SourceMode.WinGet => "WinGet package ID",
        SourceMode.Chocolatey => "Chocolatey package ID",
        SourceMode.GitHub => "GitHub repository (owner/name)",
        SourceMode.Link => "Download link (HTTPS)",
        _ => "App name",
    };

    private BuildRequest CreateRequest(BuildSourceKind kind, string? packageId)
    {
        static string? Value(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        return new BuildRequest
        {
            Kind = kind,
            PackageId = packageId,
            InstallerPath = kind == BuildSourceKind.Local ? InstallerPath.Trim().Trim('"') : null,
            ExpectedSha256 = Value(ExpectedSha256),
            Version = Value(Version),
            Locale = Value(Locale),
            OutputPath = Shell.Settings.OutputPath,
            Architecture = Architecture,
            ArchitectureExplicit = ArchitectureExplicit,
            Scope = Scope,
            DisplayName = Value(DisplayName),
            Publisher = Value(Publisher),
            AppVersion = Value(AppVersion),
            Description = Value(Description),
            InstallArgs = Value(InstallArgs),
            UninstallArgs = Value(UninstallArgs),
            DetectionDisplayName = Value(DetectionDisplayName),
            DetectionMinimumVersion = Value(DetectionMinimumVersion),
            ExpectedPublisher = ExpectedPublisher.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            AllowUnsigned = AllowUnsigned,
            AdditionalFiles = AdditionalFiles.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList(),
            LogoPath = Value(LogoPath),
            NoAutoIcon = NoAutoIcon,
            SigningCertificateThumbprint = Shell.Settings.SigningCertificateThumbprint,
            TimestampServer = Shell.Settings.TimestampServer,
        };
    }

    [RelayCommand(CanExecute = nameof(CanBuild))]
    private void Build()
    {
        var id = Identifier.Trim();
        Action<BuildResult> done = result => LastResult = result;
        switch (Mode)
        {
            case SourceMode.File:
                Shell.QueueBuild(CreateRequest(BuildSourceKind.Local, null), Path.GetFileName(InstallerPath.Trim().Trim('"')), done);
                break;
            case SourceMode.WinGet:
                Shell.QueueBuild(CreateRequest(BuildSourceKind.WinGet, id), id, done);
                break;
            case SourceMode.Chocolatey:
                Shell.QueueBuild(CreateRequest(BuildSourceKind.Chocolatey, id), id, done);
                break;
            case SourceMode.GitHub:
            {
                if (!GitHubReleases.IsRepo(id)) { Shell.ShowNotice("Enter the repository as owner/name, for example notepad-plus-plus/notepad-plus-plus.", error: true); return; }
                var request = CreateRequest(BuildSourceKind.Vendor, id);
                request.KnownGitHubRepo = id;
                request.AppName = id.Split('/')[1];
                Shell.QueueBuild(request, id, done);
                break;
            }
            case SourceMode.Link:
            {
                if (!Uri.TryCreate(id, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) { Shell.ShowNotice("The download link must be an HTTPS address.", error: true); return; }
                var request = CreateRequest(BuildSourceKind.Vendor, id);
                request.Download = new VendorDownload(id, string.IsNullOrWhiteSpace(Version) ? null : Version.Trim(), null, uri.Host, "url", id);
                request.AppName = string.IsNullOrWhiteSpace(DisplayName) ? null : DisplayName.Trim();
                if (request.ExpectedPublisher.Count == 0) ShowAdvanced = true;
                Shell.QueueBuild(request, uri.Host, done);
                break;
            }
            default:
            {
                var request = CreateRequest(BuildSourceKind.Auto, null);
                request.AppName = id;
                Shell.QueueBuild(request, id, done);
                break;
            }
        }
        Shell.ShowNotice("The build is queued. Progress is in the bar below.");
    }

    [RelayCommand]
    private void OpenResult()
    {
        if (LastResult is { } result) MainViewModel.OpenFolder(result.Path);
    }

    [RelayCommand]
    private void ShowResultInLibrary()
    {
        if (LastResult is not { } result) return;
        Shell.Library.Select(result.Path);
        Shell.CurrentPage = Shell.Library;
    }

    [RelayCommand]
    private void Reset()
    {
        Identifier = InstallerPath = Version = Locale = ExpectedSha256 = string.Empty;
        DisplayName = Publisher = AppVersion = Description = InstallArgs = UninstallArgs = string.Empty;
        DetectionDisplayName = DetectionMinimumVersion = ExpectedPublisher = LogoPath = AdditionalFiles = string.Empty;
        NoAutoIcon = AllowUnsigned = ArchitectureExplicit = false;
        Scope = "machine";
        Architecture = Shell.Settings.Architecture;
        Inspection = null;
        LastResult = null;
    }
}

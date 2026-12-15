using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Win32Packager.App.Services;
using Win32Packager.Core.Common;
using Win32Packager.Core.Library;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Publishing;

namespace Win32Packager.App.ViewModels;

public sealed partial class TenantChoice(GraphSession session, bool selected) : ObservableObject
{
    public GraphSession Session { get; } = session;
    public string Name => Session.TenantName;
    public string Account => Session.Account;
    [ObservableProperty] private bool _selected = selected;
}

public sealed record GroupChip(string Name, string? Id, AssignmentIntent Intent, bool Exclude, string? SourceTenantId = null)
{
    public string Label => Exclude ? $"Exclude {Name}" : Name;
}

public sealed record ReviewedJob(PackageRecord Package, GraphSession Tenant, ReviewedDeployment Deployment);
public sealed record RolloutRow(string Title, string Context, IReadOnlyList<string> Targets);
public sealed record PublishPlan(IReadOnlyList<ReviewedJob> Jobs, PublishOptions Template)
{
    // Pass the exact group IDs and previous app ID the operator reviewed. Never re-copy a changed assignment.
    public PublishOptions OptionsFor(ReviewedJob job) => new()
    {
        AllowUnvalidated = Template.AllowUnvalidated && !job.Package.IsValidated,
        AllowDuplicate = Template.AllowDuplicate,
        StrictDuplicateCheck = true,
        KeepOnFailure = Template.KeepOnFailure,
        SupersedeAppId = job.Deployment.PreviousAppId,
        SupersedenceType = Template.SupersedenceType,
        Assignments = job.Deployment.Assignments.Select(a => AssignmentSpec.Create(a.Intent, a.Target, a.GroupId ?? a.GroupName, a.Notifications, a.Exclude)).ToList(),
    };
}

/// <summary>
/// Publish one or more packages to one or more tenants, with assignments and supersedence. Groups are chosen by
/// name and looked up in each tenant at publish time; when one tenant is selected, a group picked from the search
/// is used by its object ID.
/// </summary>
public sealed partial class PublishDialogViewModel : DialogViewModel
{
    private readonly MainViewModel _shell;

    public PublishDialogViewModel(MainViewModel shell, IReadOnlyList<PackageRecord> packages)
    {
        _shell = shell;
        Packages = packages;
        foreach (var session in shell.Sessions) Tenants.Add(new TenantChoice(session, shell.Sessions.Count == 1));
        foreach (var recent in shell.Settings.RecentTenants.Where(r => shell.Sessions.All(s => s.TenantId != r.TenantId))) RecentTenants.Add(recent);
        var defaults = shell.Settings.PublishDefaults;
        Notifications = defaults.Notifications;
        SupersedePrevious = defaults.SupersedePrevious;
        SupersedenceType = defaults.SupersedenceType;
        CopyPreviousAssignments = defaults.CopyPreviousAssignments;
        KeepOnFailure = defaults.KeepOnFailure;
    }

    public override string Title => IsReview ? "Deployment Review" : Packages.Count == 1 ? $"Publish {Packages[0].DisplayName} {Packages[0].DisplayVersion}" : $"Publish {Text.Count(Packages.Count, "package")}";

    public IReadOnlyList<PackageRecord> Packages { get; }
    public ObservableCollection<TenantChoice> Tenants { get; } = [];
    public ObservableCollection<RecentTenant> RecentTenants { get; } = [];
    public ObservableCollection<GroupChip> Groups { get; } = [];
    public ObservableCollection<GroupMatch> GroupResults { get; } = [];

    public static IReadOnlyList<string> NotificationChoices { get; } = ["showAll", "showReboot", "hideAll"];
    public static IReadOnlyList<string> SupersedenceChoices { get; } = ["update", "replace"];
    public static IReadOnlyList<AssignmentIntent> Intents { get; } = [AssignmentIntent.Required, AssignmentIntent.Available, AssignmentIntent.Uninstall];

    public bool AnyUnvalidated => Packages.Any(p => !p.IsValidated);
    public string UnvalidatedText => Text.Count(Packages.Count(p => !p.IsValidated), "package") + " has not passed the VM test.";

    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(ConnectCommand))] private string _newTenant = string.Empty;
    [ObservableProperty] private bool _connecting;
    [ObservableProperty] private string? _message;

    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(SearchGroupsCommand))] private string _groupQuery = string.Empty;
    [ObservableProperty] private AssignmentIntent _groupIntent = AssignmentIntent.Required;
    [ObservableProperty] private bool _groupExclude;
    [ObservableProperty] private bool _requiredAllDevices;
    [ObservableProperty] private bool _availableAllUsers;
    [ObservableProperty] private string _notifications = "showAll";
    [ObservableProperty] private bool _supersedePrevious;
    [ObservableProperty] private string _supersedenceType = "update";
    [ObservableProperty] private bool _copyPreviousAssignments;
    [ObservableProperty] private bool _allowUnvalidated;
    [ObservableProperty] private bool _allowDuplicate;
    [ObservableProperty] private bool _keepOnFailure;
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(PublishCommand))] private bool _isReview;
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(PublishCommand))] private bool _checking;
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(PublishCommand))] private bool _acceptWarnings;
    [ObservableProperty] private string _reviewStatus = string.Empty;
    public ObservableCollection<PackageEvidence> Evidence { get; } = [];
    public ObservableCollection<RolloutRow> Scope { get; } = [];
    public ObservableCollection<ReviewFinding> Findings { get; } = [];
    public bool HasWarnings => Findings.Any(f => f.Level == "Warning");
    private string? _groupResultsTenant;
    private PublishPlan? _reviewedPlan;

    partial void OnIsReviewChanged(bool value) => OnPropertyChanged(nameof(Title));

    private IEnumerable<GraphSession> Chosen => Tenants.Where(t => t.Selected).Select(t => t.Session);

    private bool CanConnect() => NewTenant.Trim().Length > 2 && !Connecting;

    [RelayCommand(CanExecute = nameof(CanConnect))]
    private async Task ConnectAsync() => await ConnectToAsync(NewTenant.Trim());

    [RelayCommand]
    private async Task ConnectRecentAsync(RecentTenant recent) => await ConnectToAsync(recent.Tenant);

    private async Task ConnectToAsync(string tenant)
    {
        Connecting = true;
        Message = $"Signing in to {tenant}. Complete the sign-in in the browser.";
        try
        {
            var session = await Task.Run(() => _shell.ConnectAsync(tenant));
            var existing = Tenants.FirstOrDefault(t => t.Session.TenantId == session.TenantId);
            if (existing is not null) Tenants.Remove(existing);
            Tenants.Add(new TenantChoice(session, true));
            foreach (var recent in RecentTenants.Where(r => r.TenantId == session.TenantId).ToList()) RecentTenants.Remove(recent);
            NewTenant = string.Empty;
            Message = $"Connected to {session.TenantName} as {session.Account}.";
        }
        catch (Exception ex)
        {
            Message = FriendlyError.Explain(ex);
        }
        finally
        {
            Connecting = false;
            ConnectCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanSearchGroups() => GroupQuery.Trim().Length >= 2;

    [RelayCommand(CanExecute = nameof(CanSearchGroups))]
    private async Task SearchGroupsAsync()
    {
        var session = Chosen.FirstOrDefault() ?? Tenants.FirstOrDefault()?.Session;
        var term = GroupQuery.Trim();
        GroupResults.Clear();
        _groupResultsTenant = null;
        if (session is null)
        {
            // Without a tenant the name is added as typed and looked up at publish time.
            AddGroup(term, null);
            return;
        }
        try
        {
            var found = await Task.Run(() => new IntunePublisher(session).FindGroupsAsync(term));
            _groupResultsTenant = session.TenantId;
            foreach (var group in found) GroupResults.Add(group);
            Message = found.Count == 0 ? $"No group matches '{term}' in {session.TenantName}." : null;
        }
        catch (Exception ex)
        {
            Message = FriendlyError.Explain(ex);
        }
    }

    [RelayCommand]
    private void PickGroup(GroupMatch group)
    {
        AddGroup(group.DisplayName, group.Id, _groupResultsTenant);
        GroupResults.Clear();
        GroupQuery = string.Empty;
    }

    [RelayCommand]
    private void AddTypedGroup()
    {
        if (GroupQuery.Trim().Length == 0) return;
        AddGroup(GroupQuery.Trim(), AssignmentSpec.IsGuid(GroupQuery) ? GroupQuery.Trim() : null);
        GroupQuery = string.Empty;
    }

    private void AddGroup(string name, string? id, string? sourceTenantId = null)
    {
        var intent = GroupExclude ? AssignmentIntent.Required : GroupIntent;
        if (Groups.Any(g => g.Name.Equals(name, StringComparison.OrdinalIgnoreCase) && g.Exclude == GroupExclude))
        {
            Message = $"'{name}' is already in the list. Intune allows one intent per group.";
            return;
        }
        Groups.Add(new GroupChip(name, id, intent, GroupExclude, sourceTenantId));
    }

    [RelayCommand]
    private void RemoveGroup(GroupChip chip) => Groups.Remove(chip);

    [RelayCommand]
    private async Task ReviewAsync(CancellationToken cancellationToken)
    {
        IsReview = true;
        Checking = true;
        AcceptWarnings = false;
        _reviewedPlan = null;
        Message = null;
        Evidence.Clear();
        Scope.Clear();
        Findings.Clear();
        OnPropertyChanged(nameof(HasWarnings));
        ReviewStatus = "Checking package evidence and resolving assignments in Intune…";
        foreach (var package in Packages) Evidence.Add(DeploymentReview.Evidence(package));

        var tenants = Chosen.ToList();
        var groups = Groups.ToList();
        var allDevices = RequiredAllDevices;
        var allUsers = AvailableAllUsers;
        var notifications = Notifications;
        var template = new PublishOptions
        {
            AllowUnvalidated = AllowUnvalidated,
            AllowDuplicate = AllowDuplicate,
            KeepOnFailure = KeepOnFailure,
            SupersedePrevious = SupersedePrevious,
            SupersedenceType = SupersedenceType,
            CopyPreviousAssignments = SupersedePrevious && CopyPreviousAssignments,
        };
        try
        {
            foreach (var finding in DeploymentReview.Policy(Packages, template, tenants.Count)) AddFinding(finding);
            if (Findings.Any(f => f.Level == "Block")) return;
            var jobs = new List<ReviewedJob>();
            foreach (var tenant in tenants)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    template.Assignments = groups.Select(group =>
                    {
                        // Search-picked IDs are valid only in the tenant that supplied them.
                        var identity = group.SourceTenantId == tenant.TenantId ? group.Id ?? group.Name : group.Name;
                        return AssignmentSpec.Create(group.Intent, AssignmentTarget.Group, identity, notifications, group.Exclude);
                    }).ToList();
                    if (allDevices) template.Assignments.Add(AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.AllDevices, notifications: notifications));
                    if (allUsers) template.Assignments.Add(AssignmentSpec.Create(AssignmentIntent.Available, AssignmentTarget.AllUsers, notifications: notifications));
                    foreach (var package in Packages)
                    {
                        var deployment = await new IntunePublisher(tenant).ReviewDeploymentAsync(package, template, cancellationToken);
                        cancellationToken.ThrowIfCancellationRequested();
                        jobs.Add(new(package, tenant, deployment));
                        Scope.Add(MakeRow(package, tenant.TenantName, tenant.TenantId, deployment, template.SupersedenceType));
                        foreach (var finding in DeploymentReview.ScopePolicy(deployment.Assignments)) AddFinding(finding);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AddFinding(new("Block", $"Can't verify {tenant.TenantName}", FriendlyError.Explain(ex)));
                }
            }
            if (!Findings.Any(f => f.Level == "Block"))
                _reviewedPlan = new(jobs, template);
        }
        catch (OperationCanceledException)
        {
            ReviewStatus = "Review cancelled. Nothing was published.";
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested)
                ReviewStatus = _reviewedPlan is null ? "Not ready to publish" : HasWarnings ? "Ready with warnings" : "Ready for approval";
            Checking = false;
            OnPropertyChanged(nameof(HasWarnings));
            PublishCommand.NotifyCanExecuteChanged();
        }
    }

    private void AddFinding(ReviewFinding finding)
    {
        if (!Findings.Contains(finding)) Findings.Add(finding);
    }

    internal static RolloutRow MakeRow(PackageRecord app, string tenant, string tenantId, ReviewedDeployment deployment, string supersedenceType)
    {
        var rows = deployment.Assignments.Select(a =>
        {
            var target = a.GroupId is null ? a.Describe() : $"{a.Describe()} · {a.GroupId}";
            return a.Exclude ? target : $"{target} · {a.Notifications switch
            {
                "hideAll" => "notifications hidden",
                "showReboot" => "restart notifications only",
                _ => "notifications on",
            }}";
        }).ToList();
        if (rows.Count == 0) rows.Add("Upload only · no assignments");
        var earlier = deployment.PreviousAppId is null
            ? "No earlier app will be superseded"
            : $"{(supersedenceType == "replace" ? "Replace" : "Update")} {deployment.PreviousVersion} · {deployment.PreviousAppId}";
        return new($"{tenant}  /  {app.DisplayName} {app.DisplayVersion}", $"{tenantId} · {earlier}", rows);
    }

    [RelayCommand]
    private void EditPlan()
    {
        ReviewCommand.Cancel();
        _reviewedPlan = null;
        IsReview = false;
        AcceptWarnings = false;
    }

    private bool CanPublish() => IsReview && !Checking && _reviewedPlan is not null && (!HasWarnings || AcceptWarnings);

    [RelayCommand(CanExecute = nameof(CanPublish))]
    private void Publish()
    {
        if (!CanPublish() || _reviewedPlan is not { } plan) return;
        var defaults = _shell.Settings.PublishDefaults;
        defaults.Notifications = Notifications;
        defaults.SupersedePrevious = SupersedePrevious;
        defaults.SupersedenceType = SupersedenceType;
        defaults.CopyPreviousAssignments = CopyPreviousAssignments;
        defaults.KeepOnFailure = KeepOnFailure;
        _shell.SaveSettings();
        Close(plan);
    }

    // The CI visual sample is deliberately non-publishable and never signs in to Graph.
    internal void ShowSampleReview()
    {
        Evidence.Clear();
        Scope.Clear();
        Findings.Clear();
        IsReview = true;
        ReviewStatus = "Preview example · no Intune connection";
        foreach (var package in Packages)
        {
            Evidence.Add(DeploymentReview.Evidence(package));
            var pilot = AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "Windows Apps Pilot");
            Scope.Add(MakeRow(package, "Fabrikam IT", "Example tenant", new(null, null, [pilot]), "update"));
        }
        AddFinding(new("Warning", "Pilot first", "Confirm install and detection on an enrolled pilot device before widening the assignment."));
        OnPropertyChanged(nameof(HasWarnings));
    }
}

using System.Text.Json.Nodes;
using Win32Packager.Core.Common;
using Win32Packager.Core.Packaging;

namespace Win32Packager.Core.Publishing;

public sealed record ReviewedDeployment(string? PreviousAppId, string? PreviousVersion, IReadOnlyList<AssignmentSpec> Assignments);
public sealed record ReviewFinding(string Level, string Title, string Detail);
public sealed record PackageEvidence(string Name, string Build, string Detection, string Test, string Provenance);

/// <summary>Local evidence and rollout policy. No network calls, file writes, or installer execution.</summary>
public static class DeploymentReview
{
    public static PackageEvidence Evidence(PackageRecord app)
    {
        var built = string.IsNullOrWhiteSpace(app.Build.IntuneWinSha256)
            ? "No recorded package checksum" : "SHA-256 recorded · rechecked on publish";
        var detection = app.Detection.Status switch
        {
            "Confirmed" => "Confirmed detection rule",
            "Manifest" => "Manifest-derived detection rule",
            "Guessed" => "Guessed detection · blocked",
            _ => "Unrecognised detection evidence",
        };
        var test = app.Validation switch
        {
            { Passed: true } when string.IsNullOrWhiteSpace(app.Validation.TestedAtUtc) => "VM test passed",
            { Passed: true } passed => $"VM test passed · {passed.TestedAtUtc}",
            { Passed: false } => "VM test failed",
            _ => "No VM test recorded",
        };
        var source = app.Source.Signature?.CommonName is { Length: > 0 } signer
            ? $"Recorded signer: {signer}" : "No installer signer recorded";
        return new($"{app.DisplayName} {app.DisplayVersion}".Trim(), built, detection, test, source);
    }

    public static IReadOnlyList<ReviewFinding> Policy(IReadOnlyList<PackageRecord> apps, PublishOptions options, int tenants)
    {
        var result = new List<ReviewFinding>();
        if (apps.Count == 0) result.Add(new("Block", "No packages", "Select at least one built package."));
        if (tenants == 0) result.Add(new("Block", "No tenants selected", "Connect and select at least one Intune tenant."));
        foreach (var app in apps)
        {
            var evidence = Evidence(app);
            if (app.Detection.Status == "Guessed")
                result.Add(new("Block", evidence.Name, "Detection is a guess. Learn detection on a disposable VM or rebuild with a known rule."));
            if (Dependencies.Unbuilt(app).Count > 0)
                result.Add(new("Block", evidence.Name, "Build its missing dependencies from the Library first."));
            if (!app.IsValidated && !options.AllowUnvalidated)
                result.Add(new("Block", evidence.Name, "The package has not passed its VM test. Test it or explicitly allow unvalidated publishing."));
            else if (!app.IsValidated)
                result.Add(new("Warning", evidence.Name, "Publishing without a passed VM test. The installer or detection rule may fail."));
        }
        if (options.SupersedePrevious && options.SupersedenceType == "replace")
            result.Add(new("Warning", "Replace the earlier version", "If a matching earlier version is found, Intune can uninstall it before installing this version."));
        if (options.AllowDuplicate)
            result.Add(new("Warning", "Duplicates allowed", "Publishing can create another app with the same name and version."));
        if (options.KeepOnFailure)
            result.Add(new("Warning", "Partial app may remain", "A failed upload can leave an unfinished app in the tenant."));
        return result;
    }

    /// <summary>Do not drop a filter or a custom rollout setting while copying an assignment.</summary>
    internal static IReadOnlyList<AssignmentSpec> ReadInherited(IEnumerable<JsonNode?> rows)
    {
        var assignments = rows.ToList();
        foreach (var row in assignments)
        {
            var target = row?["target"];
            var filterType = target?["deviceAndAppManagementAssignmentFilterType"]?.GetValue<string>();
            var filterId = target?["deviceAndAppManagementAssignmentFilterId"]?.GetValue<string>();
            var source = row?["source"]?.GetValue<string>();
            var intent = row?["intent"]?.GetValue<string>();
            if (target is null || source is not (null or "direct") || intent is not ("required" or "available" or "uninstall") ||
                (!string.IsNullOrEmpty(filterId) && filterId != Guid.Empty.ToString()) ||
                filterType is not (null or "none") ||
                row?["settings"]?["installTimeSettings"] is not null ||
                row?["settings"]?["restartSettings"] is not null ||
                row?["settings"]?["autoUpdateSettings"]?["autoUpdateSupersededAppsState"]?.GetValue<string>() is not (null or "notConfigured") ||
                row?["settings"]?["deliveryOptimizationPriority"]?.GetValue<string>() is not (null or "notConfigured"))
                throw new PackagerException("The earlier version uses an assignment filter, policy set or unsupported rollout setting. Copying would change its scope or behaviour. Turn off copying and review explicit assignments.");
        }
        var unsupported = new List<string>();
        var copied = Assignments.FromGraph(assignments, unsupported.Add);
        if (unsupported.Count > 0)
            throw new PackagerException("The earlier version contains an assignment DeployHarbour cannot copy safely. Turn off copying and review explicit assignments.");
        return Assignments.Validate(copied);
    }

    public static IReadOnlyList<ReviewFinding> ScopePolicy(IReadOnlyList<AssignmentSpec> assignments)
    {
        var result = new List<ReviewFinding>();
        if (assignments.Any(a => a is { Exclude: false, Target: AssignmentTarget.AllDevices, Intent: AssignmentIntent.Required }))
            result.Add(new("Warning", "Required on all devices", "Intune can install on all enrolled devices in the selected tenants. Start with a pilot group instead."));
        if (assignments.Any(a => a is { Exclude: false, Intent: AssignmentIntent.Uninstall }))
            result.Add(new("Warning", "Uninstall assignment", "Intune can remove this app from targeted devices."));
        if (assignments.Any(a => !a.Exclude && a.Notifications == "hideAll"))
            result.Add(new("Warning", "Notifications hidden", "Users will not receive install or restart notifications for these assignments."));
        return result;
    }
}

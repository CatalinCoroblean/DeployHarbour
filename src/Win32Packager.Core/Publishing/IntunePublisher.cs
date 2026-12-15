using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Win32Packager.Core.Common;
using Win32Packager.Core.Net;
using Win32Packager.Core.Packaging;

namespace Win32Packager.Core.Publishing;

public sealed class PublishOptions
{
    public bool AllowUnvalidated { get; set; }
    public bool AllowDuplicate { get; set; }
    /// <summary>Stop if a previously reviewed duplicate check can no longer be performed.</summary>
    public bool StrictDuplicateCheck { get; set; }
    public bool KeepOnFailure { get; set; }
    public List<string> RoleScopeTagIds { get; set; } = [];
    public List<AssignmentSpec> Assignments { get; set; } = [];
    public bool SupersedePrevious { get; set; }
    public string? SupersedeAppId { get; set; }
    /// <summary>"update" (replaces in place) or "replace" (uninstalls the old app first).</summary>
    public string SupersedenceType { get; set; } = "update";
    public bool CopyPreviousAssignments { get; set; }
}

public sealed record GroupMatch(string Id, string DisplayName, string? Description, string Kind);

/// <summary>
/// Creates the Win32 app in Intune from a built package and uploads its content (Graph beta, like the Intune portal).
/// Refuses packages that have not passed the VM test unless allowed, and never publishes a guessed detection rule.
/// Groups, the superseded app and duplicates are all checked before anything is created. If the content upload
/// succeeds but assignment or supersedence fails, the app is kept and the failure is reported.
/// </summary>
public sealed class IntunePublisher(GraphSession graph, IProgressLog? log = null)
{
    private const int ChunkSize = 6 * 1024 * 1024;
    private readonly IProgressLog _log = log ?? NullLog.Instance;

    public static string Escape(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static string IdOf(JsonNode? node) => node?["id"]?.GetValue<string>() ?? string.Empty;

    public async Task<IReadOnlyList<GroupMatch>> FindGroupsAsync(string query, int top = 25, CancellationToken cancellationToken = default)
    {
        var term = query.Replace("\"", string.Empty, StringComparison.Ordinal).Trim();
        if (term.Length < 2) throw new PackagerException("Type at least 2 characters.");
        var uri = "v1.0/groups?$search=" + Uri.EscapeDataString($"\"displayName:{term}\"") +
            $"&$select=id,displayName,description,groupTypes,membershipRule&$orderby=displayName&$count=true&$top={top}";
        var page = await graph.SendAsync(HttpMethod.Get, uri, headers: new Dictionary<string, string> { ["ConsistencyLevel"] = "eventual" }, cancellationToken: cancellationToken).ConfigureAwait(false);
        var result = new List<GroupMatch>();
        foreach (var group in page?["value"]?.AsArray() ?? [])
        {
            if (group is null) continue;
            var types = group["groupTypes"]?.AsArray().Select(t => t?.GetValue<string>()).ToList() ?? [];
            var kind = types.Contains("DynamicMembership") ? "Dynamic" : types.Contains("Unified") ? "Microsoft 365" : "Security";
            result.Add(new GroupMatch(group["id"]!.GetValue<string>(), group["displayName"]?.GetValue<string>() ?? string.Empty, group["description"]?.GetValue<string>(), kind));
        }
        return result;
    }

    /// <summary>Gives every group spec an object ID: IDs are checked, names must match exactly one group in this tenant.</summary>
    private async Task ResolveGroupsAsync(IEnumerable<AssignmentSpec> specs, CancellationToken cancellationToken)
    {
        foreach (var spec in specs.Where(s => s.Target == AssignmentTarget.Group))
        {
            if (spec.GroupId is not null)
            {
                try
                {
                    var group = await graph.SendAsync(HttpMethod.Get, $"v1.0/groups/{spec.GroupId}?$select=id,displayName", cancellationToken: cancellationToken).ConfigureAwait(false);
                    var id = group?["id"]?.GetValue<string>();
                    if (!string.Equals(id, spec.GroupId, StringComparison.OrdinalIgnoreCase))
                        throw new PackagerException($"Intune did not confirm group {spec.GroupId} in {graph.TenantName}.");
                    spec.GroupName = group?["displayName"]?.GetValue<string>();
                }
                catch (GraphException ex)
                {
                    throw new PackagerException($"Group {spec.GroupId} was not found in {graph.TenantName} ({ex.Message}).", ex);
                }
                continue;
            }
            List<JsonNode?> found;
            try
            {
                found = await graph.GetCollectionAsync("v1.0/groups?$select=id,displayName&$filter=" + Uri.EscapeDataString($"displayName eq '{Escape(spec.GroupName!)}'"), cancellationToken: cancellationToken).ConfigureAwait(false);
            }
            catch (GraphException ex)
            {
                throw new PackagerException($"Looking up group '{spec.GroupName}' failed: {ex.Message}. Group names need the Group.ReadBasic.All permission; reconnect, or give the group object ID.", ex);
            }
            if (found.Count == 0) throw new PackagerException($"No group named '{spec.GroupName}' exists in {graph.TenantName}.");
            if (found.Count > 1) throw new PackagerException($"{found.Count} groups are named '{spec.GroupName}' in {graph.TenantName}. Give the object ID instead: {string.Join(", ", found.Select(f => f?["id"]?.GetValue<string>()))}");
            var resolvedId = found[0]?["id"]?.GetValue<string>();
            if (resolvedId is null || !AssignmentSpec.IsGuid(resolvedId))
                throw new PackagerException($"Intune did not return a valid object ID for '{spec.GroupName}' in {graph.TenantName}.");
            spec.GroupId = resolvedId;
            spec.GroupName = found[0]?["displayName"]?.GetValue<string>() ?? spec.GroupName;
        }
    }

    /// <summary>Read-only snapshot of effective assignments and the earlier version, if any.</summary>
    public async Task<ReviewedDeployment> ReviewDeploymentAsync(PackageRecord app, PublishOptions options, CancellationToken cancellationToken = default)
    {
        var specs = options.Assignments.Select(a => AssignmentSpec.Create(a.Intent, a.Target, a.GroupId ?? a.GroupName, a.Notifications, a.Exclude)).ToList();
        await ResolveGroupsAsync(specs, cancellationToken).ConfigureAwait(false);
        Assignments.Validate(specs);
        JsonNode? previous = null;
        if (!options.AllowDuplicate || options.SupersedePrevious)
        {
            var filter = "beta/deviceAppManagement/mobileApps?$filter=" + Uri.EscapeDataString($"displayName eq '{Escape(app.DisplayName)}'");
            var sameName = await graph.GetCollectionAsync(filter, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!options.AllowDuplicate && sameName.Any(a => a?["@odata.type"]?.GetValue<string>() == "#microsoft.graph.win32LobApp" &&
                a?["displayVersion"]?.GetValue<string>() == app.DisplayVersion))
                throw new PackagerException($"'{app.DisplayName}' {app.DisplayVersion} already exists. Enable duplicates only if you intend to create another copy.");
            if (options.SupersedePrevious)
                previous = Assignments.SelectSupersedeCandidate(sameName, app.DisplayName, app.Publisher, app.DisplayVersion);
        }
        var previousId = previous is null ? null : IdOf(previous);
        if (previous is not null && string.IsNullOrWhiteSpace(previousId))
            throw new PackagerException("Intune returned an earlier version without an app ID.");
        if (previousId is not null && options.CopyPreviousAssignments)
        {
            var live = await graph.GetCollectionAsync($"beta/deviceAppManagement/mobileApps/{previousId}/assignments", cancellationToken: cancellationToken).ConfigureAwait(false);
            var copied = DeploymentReview.ReadInherited(live);
            // Match by the verified object ID, not by display name. Explicit choices override inherited rows.
            specs = [.. Assignments.Merge(specs, copied)];
            await ResolveGroupsAsync(specs.Where(a => a.Target == AssignmentTarget.Group && string.IsNullOrEmpty(a.GroupName)), cancellationToken).ConfigureAwait(false);
            Assignments.Validate(specs);
        }
        return new(previousId, previous?["displayVersion"]?.GetValue<string>(), specs);
    }

    internal static JsonObject AppBody(PackageRecord app, string? detectionScript)
    {
        JsonObject rule = app.Detection.Type == "msiProductCode"
            ? new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.win32LobAppProductCodeRule",
                ["ruleType"] = "detection",
                ["productCode"] = app.Detection.ProductCode,
                ["productVersionOperator"] = "notConfigured",
                ["productVersion"] = null,
            }
            : new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.win32LobAppPowerShellScriptRule",
                ["ruleType"] = "detection",
                ["enforceSignatureCheck"] = app.ScriptsSigned,
                ["runAs32Bit"] = false,
                ["scriptContent"] = detectionScript,
                ["operationType"] = "notConfigured",
                ["operator"] = "notConfigured",
            };
        var signer = app.Source.Signature?.CommonName;
        var validated = app.IsValidated;
        var notes = $"Built by {AppInfo.Name} {app.Build.ToolVersion} on {app.Build.BuiltAtUtc}. Source: {app.Source.Type} {app.Source.FileName}, SHA-256 {app.Source.Sha256}. " +
            $"Signer: {(string.IsNullOrEmpty(signer) ? "unsigned" : signer)}{(app.Source.PublisherPinned ? " (pinned)" : string.Empty)}. " +
            $"Validation: {(validated ? $"passed on {app.Validation!.Machine} {app.Validation.TestedAtUtc}" : "NOT VALIDATED")}.";
        var returnCodes = new JsonArray();
        foreach (var code in app.ReturnCodes)
            returnCodes.Add(new JsonObject { ["@odata.type"] = "#microsoft.graph.win32LobAppReturnCode", ["returnCode"] = code.ReturnCode, ["type"] = code.Type });
        var body = new JsonObject
        {
            ["@odata.type"] = "#microsoft.graph.win32LobApp",
            ["displayName"] = app.DisplayName,
            ["description"] = app.Description ?? app.DisplayName,
            ["publisher"] = app.Publisher,
            ["displayVersion"] = app.DisplayVersion,
            ["notes"] = notes,
            ["fileName"] = app.IntuneWinFile,
            ["setupFilePath"] = app.SetupFile,
            ["installCommandLine"] = app.InstallCommandLine,
            ["uninstallCommandLine"] = app.UninstallCommandLine,
            ["installExperience"] = new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.win32LobAppInstallExperience",
                ["runAsAccount"] = app.InstallContext,
                ["deviceRestartBehavior"] = app.RestartBehavior,
                ["maxRunTimeInMinutes"] = app.MaxRunTimeInMinutes,
            },
            ["returnCodes"] = returnCodes,
            ["rules"] = new JsonArray { rule },
            ["minimumSupportedOperatingSystem"] = new JsonObject { ["@odata.type"] = "#microsoft.graph.windowsMinimumOperatingSystem", ["v10_1607"] = true },
        };
        switch (app.Architecture)
        {
            case "x86": body["applicableArchitectures"] = "x86,x64"; break;
            case "arm64": body["allowedArchitectures"] = "arm64"; break;
            default: body["applicableArchitectures"] = "x64"; break;
        }
        if (!string.IsNullOrEmpty(app.InformationUrl)) body["informationUrl"] = app.InformationUrl;
        if (!string.IsNullOrEmpty(app.LogoFile))
        {
            var logo = Path.Combine(app.Folder, app.LogoFile);
            if (File.Exists(logo))
            {
                body["largeIcon"] = new JsonObject
                {
                    ["@odata.type"] = "#microsoft.graph.mimeContent",
                    ["type"] = app.LogoFile.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? "image/png" : "image/jpeg",
                    ["value"] = Convert.ToBase64String(File.ReadAllBytes(logo)),
                };
            }
        }
        return body;
    }

    /// <summary>Checks that must pass before Graph is touched. Returns warnings to show.</summary>
    public static IReadOnlyList<string> Preflight(PackageRecord app, PublishOptions options)
    {
        var warnings = new List<string>();
        if (app.Repair()) { app.Save(); warnings.Add("Repaired the application name in App.json (written as NoAutoIcon by versions 2.0 to 2.3.1)."); }
        if (options.SupersedePrevious && options.SupersedeAppId is not null) throw new PackagerException("Choose supersede the previous version or a specific app, not both.");
        if (options.CopyPreviousAssignments && !options.SupersedePrevious && options.SupersedeAppId is null) throw new PackagerException("Copying assignments needs an app to supersede.");
        if (options.SupersedenceType is not "update" and not "replace") throw new PackagerException("Supersedence is 'update' or 'replace'.");
        Assignments.Validate(options.Assignments);
        if (app.Detection.Status == "Guessed")
            throw new PackagerException("The detection rule is a guess. Run the VM test with Learn detection on a disposable VM, or rebuild with a detection display name.");
        if (!app.IsValidated && !options.AllowUnvalidated)
            throw new PackagerException("The package has not passed the VM test. Test it on a disposable VM, or choose to publish without validation.");
        var hash = Files.Sha256(app.IntuneWinPath);
        if (!hash.Equals(app.Build.IntuneWinSha256, StringComparison.OrdinalIgnoreCase))
            throw new PackagerException($"The .intunewin hash ({hash}) does not match App.json ({app.Build.IntuneWinSha256}). The package changed after it was built.");
        var check = IntuneWin.Verify(app.IntuneWinPath);
        if (!check.Passed) throw new PackagerException("The package failed verification: " + string.Join("; ", check.Failures));
        if (app.Detection.Type == "script" && !app.ScriptsSigned)
            warnings.Add("The install, uninstall and detection scripts are unsigned. Devices that enforce AllSigned through Group Policy will fail them.");
        if (Dependencies.Unbuilt(app) is { Count: > 0 } unbuilt)
            throw new PackagerException($"{app.DisplayName} needs {string.Join(", ", unbuilt.Select(d => d.Label))}, which {(unbuilt.Count == 1 ? "has" : "have")} no built package yet. Build dependencies from the Library first.");
        return warnings;
    }

    public async Task<PublishInfo> PublishAsync(PackageRecord app, PublishOptions options, CancellationToken cancellationToken = default)
    {
        foreach (var warning in Preflight(app, options)) _log.Warn(warning);
        graph.Warning += _log.Warn;
        try
        {
            return await PublishCoreAsync(app, options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            graph.Warning -= _log.Warn;
        }
    }

    private async Task<PublishInfo> PublishCoreAsync(PackageRecord app, PublishOptions options, CancellationToken cancellationToken)
    {
        var specs = options.Assignments.Select(s => AssignmentSpec.Create(s.Intent, s.Target, s.GroupId ?? s.GroupName, s.Notifications, s.Exclude)).ToList();
        string? detectionScript = null;
        if (app.Detection.Type == "script")
            detectionScript = Convert.ToBase64String(await File.ReadAllBytesAsync(Path.Combine(app.Folder, app.Detection.ScriptFile ?? "Detection.ps1"), cancellationToken).ConfigureAwait(false));
        var body = AppBody(app, detectionScript);
        if (options.RoleScopeTagIds.Count > 0) body["roleScopeTagIds"] = new JsonArray(options.RoleScopeTagIds.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray());
        Files.SaveJsonAtomic(Path.Combine(app.Folder, "Publish-Request.json"), body);

        var nameFilter = "beta/deviceAppManagement/mobileApps?$filter=" + Uri.EscapeDataString($"displayName eq '{Escape(app.DisplayName)}'");
        List<JsonNode?>? sameName = null;
        if (!options.AllowDuplicate)
        {
            try
            {
                sameName = await graph.GetCollectionAsync(nameFilter, cancellationToken: cancellationToken).ConfigureAwait(false);
                var duplicate = sameName.FirstOrDefault(a => a?["@odata.type"]?.GetValue<string>() == "#microsoft.graph.win32LobApp" && a?["displayVersion"]?.GetValue<string>() == app.DisplayVersion);
                if (duplicate is not null)
                    throw new DuplicateAppException($"'{app.DisplayName}' {app.DisplayVersion} already exists in {graph.TenantName} (id {IdOf(duplicate)}). Publish anyway to create another.", duplicate["id"]!.GetValue<string>());
            }
            catch (GraphException ex) when (!options.StrictDuplicateCheck)
            {
                _log.Warn($"The duplicate check was skipped: {ex.Message}");
            }
        }

        JsonNode? superseded = null;
        if (options.SupersedeAppId is not null)
        {
            try { superseded = await graph.SendAsync(HttpMethod.Get, $"beta/deviceAppManagement/mobileApps/{options.SupersedeAppId}", cancellationToken: cancellationToken).ConfigureAwait(false); }
            catch (GraphException ex) { throw new PackagerException($"App {options.SupersedeAppId} was not found in {graph.TenantName}: {ex.Message}", ex); }
        }
        else if (options.SupersedePrevious)
        {
            sameName ??= await graph.GetCollectionAsync(nameFilter, cancellationToken: cancellationToken).ConfigureAwait(false);
            superseded = Assignments.SelectSupersedeCandidate(sameName, app.DisplayName, app.Publisher, app.DisplayVersion);
            if (superseded is null) _log.Warn($"No earlier version of '{app.DisplayName}' is in {graph.TenantName}; nothing to supersede.");
        }
        if (superseded is not null && options.CopyPreviousAssignments)
        {
            var previous = await graph.GetCollectionAsync($"beta/deviceAppManagement/mobileApps/{IdOf(superseded)}/assignments", cancellationToken: cancellationToken).ConfigureAwait(false);
            var copied = Assignments.FromGraph(previous, _log.Warn);
            specs = [.. Assignments.Merge(specs, copied)];
            _log.Info($"Copying {Text.Count(copied.Count, "assignment")} from {superseded["displayName"]} {superseded["displayVersion"]}.");
        }
        await ResolveGroupsAsync(specs, cancellationToken).ConfigureAwait(false);
        var summary = Assignments.Summary(specs);
        // Dependencies go to the tenant first, so the app is never created without what it needs.
        var dependencies = await EnsureDependenciesAsync(app, options, cancellationToken).ConfigureAwait(false);

        // ---- Create and upload --------------------------------------------------------------------------
        using var content = IntuneWin.Open(app.IntuneWinPath);
        string? appId = null;
        try
        {
            var created = await graph.SendAsync(HttpMethod.Post, "beta/deviceAppManagement/mobileApps", body, cancellationToken: cancellationToken).ConfigureAwait(false);
            appId = IdOf(created);
            if (appId.Length == 0) throw new PackagerException("Intune did not return the new app's ID.");
            _log.Info($"Created app {appId} in {graph.TenantName}");
            var appUri = $"beta/deviceAppManagement/mobileApps/{appId}/microsoft.graph.win32LobApp";
            var contentVersion = await graph.SendAsync(HttpMethod.Post, $"{appUri}/contentVersions", new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false);
            var versionId = contentVersion!["id"]!.GetValue<string>();
            var file = await graph.SendAsync(HttpMethod.Post, $"{appUri}/contentVersions/{versionId}/files", new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.mobileAppContentFile",
                ["name"] = content.FileName,
                ["size"] = content.UnencryptedContentSize,
                ["sizeEncrypted"] = content.EncryptedSize,
                ["manifest"] = null,
                ["isDependency"] = false,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            var fileUri = $"{appUri}/contentVersions/{versionId}/files/{file!["id"]!.GetValue<string>()}";
            file = await WaitForFileStateAsync(fileUri, "azureStorageUriRequestSuccess", cancellationToken).ConfigureAwait(false);
            var sas = file["azureStorageUri"]!.GetValue<string>();

            await UploadBlocksAsync(content.EncryptedFile, () => sas, async () =>
            {
                await graph.SendAsync(HttpMethod.Post, $"{fileUri}/renewUpload", new JsonObject(), cancellationToken: cancellationToken).ConfigureAwait(false);
                var renewed = await WaitForFileStateAsync(fileUri, "azureStorageUriRenewalSuccess", cancellationToken).ConfigureAwait(false);
                sas = renewed["azureStorageUri"]!.GetValue<string>();
            }, cancellationToken).ConfigureAwait(false);

            var enc = content.Encryption;
            var commit = new JsonObject
            {
                ["fileEncryptionInfo"] = new JsonObject
                {
                    ["@odata.type"] = "#microsoft.graph.fileEncryptionInfo",
                    ["encryptionKey"] = enc.EncryptionKey,
                    ["macKey"] = enc.MacKey,
                    ["initializationVector"] = enc.InitializationVector,
                    ["mac"] = enc.Mac,
                    ["profileIdentifier"] = enc.ProfileIdentifier,
                    ["fileDigest"] = enc.FileDigest,
                    ["fileDigestAlgorithm"] = enc.FileDigestAlgorithm,
                },
            };
            for (var attempt = 1; ; attempt++)
            {
                await graph.SendAsync(HttpMethod.Post, $"{fileUri}/commit", commit, cancellationToken: cancellationToken).ConfigureAwait(false);
                try
                {
                    await WaitForFileStateAsync(fileUri, "commitFileSuccess", cancellationToken).ConfigureAwait(false);
                    break;
                }
                catch (PackagerException ex) when (attempt < 2 && ex.Message.Contains("commitFileFailed", StringComparison.Ordinal))
                {
                    _log.Warn("Intune reported commitFileFailed; committing once more.");
                    await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
                }
            }
            await graph.SendAsync(HttpMethod.Patch, $"beta/deviceAppManagement/mobileApps/{appId}", new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.win32LobApp",
                ["committedContentVersion"] = versionId,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (Exception) when (appId is { Length: > 0 } failedId && !options.KeepOnFailure)
        {
            _log.Warn($"Publishing failed; deleting the incomplete app {failedId}. Keep failed apps (Settings) to troubleshoot in the portal.");
            try { await graph.SendAsync(HttpMethod.Delete, $"beta/deviceAppManagement/mobileApps/{failedId}", cancellationToken: CancellationToken.None).ConfigureAwait(false); }
            catch (GraphException ex) { _log.Warn($"Could not delete app {failedId}: {ex.Message}"); }
            throw;
        }

        // Keep the uploaded app for recovery, but never assign it before its requested links succeed.
        var newId = appId!;
        var problems = new List<string>();
        var requiresRelationships = superseded is not null || dependencies.Count > 0;
        var (relationshipsApplied, assignmentsApplied) = await ApplyRelationshipsAndAssignmentsAsync(
            requiresRelationships ? LinkRelationshipsAsync : null,
            specs.Count > 0 ? AssignAsync : null,
            ex =>
            {
                problems.Add($"Intune could not link the requested dependencies or supersedence: {ex.Message}.");
                if (specs.Count > 0)
                    problems.Add("The app was left unassigned. Fix the relationships in the Intune admin centre before assigning it.");
            },
            ex => problems.Add($"Assignment failed: {ex.Message}")).ConfigureAwait(false);

        async Task LinkRelationshipsAsync()
        {
            var relationships = Assignments.RelationshipsBody(superseded is null ? null : IdOf(superseded), options.SupersedenceType, dependencies.Select(d => d.AppId));
            await graph.SendAsync(HttpMethod.Post, $"beta/deviceAppManagement/mobileApps/{newId}/updateRelationships", relationships, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (superseded is not null) _log.Info($"Supersedes {superseded["displayName"]} {superseded["displayVersion"]} ({options.SupersedenceType}).");
            foreach (var (package, dependencyId) in dependencies) _log.Info($"Depends on {package.DisplayName} ({dependencyId}), installed automatically.");
        }

        async Task AssignAsync()
        {
            await graph.SendAsync(HttpMethod.Post, $"beta/deviceAppManagement/mobileApps/{newId}/assign", Assignments.Body(specs), cancellationToken: cancellationToken).ConfigureAwait(false);
            _log.Info($"Assigned: {summary}");
        }

        var publish = new PublishInfo
        {
            AppId = newId,
            TenantId = graph.TenantId,
            TenantName = graph.TenantName,
            Account = graph.Account,
            PublishedAtUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
            Assignments = assignmentsApplied ? summary : specs.Count == 0 || (requiresRelationships && !relationshipsApplied) ? "none" : "not confirmed",
            SupersededAppId = relationshipsApplied ? superseded?["id"]?.GetValue<string>() : null,
            SupersededVersion = relationshipsApplied ? superseded?["displayVersion"]?.GetValue<string>() : null,
            SupersedenceType = relationshipsApplied && superseded is not null ? options.SupersedenceType : null,
            Warnings = problems,
        };
        if (app.Publications.Count == 0 && app.Publish is not null) app.Publications.Add(app.Publish);
        app.Publications.Add(publish);
        app.Publish = publish;
        app.Save();
        foreach (var problem in problems) _log.Warn(problem);
        if (problems.Count > 0) _log.Warn($"The app {newId} was created and its content is committed. Fix the items above in the Intune admin centre.");
        else _log.Info(specs.Count == 0 ? $"Published {app.DisplayName} {app.DisplayVersion}. The app has no assignments." : $"Published {app.DisplayName} {app.DisplayVersion}.");
        return publish;
    }

    internal static async Task<(bool RelationshipsApplied, bool AssignmentsApplied)> ApplyRelationshipsAndAssignmentsAsync(
        Func<Task>? linkRelationships, Func<Task>? assign, Action<GraphException> reportRelationshipFailure, Action<GraphException> reportAssignmentFailure)
    {
        if (linkRelationships is not null)
        {
            try { await linkRelationships().ConfigureAwait(false); }
            catch (GraphException ex)
            {
                reportRelationshipFailure(ex);
                return (false, false);
            }
        }

        if (assign is null) return (linkRelationships is not null, false);
        try
        {
            await assign().ConfigureAwait(false);
            return (linkRelationships is not null, true);
        }
        catch (GraphException ex)
        {
            reportAssignmentFailure(ex);
            return (linkRelationships is not null, false);
        }
    }

    /// <summary>
    /// The Intune app ID of each dependency: an app already in the tenant with the dependency package's name and a
    /// version at least the minimum needed, else the dependency package published now (without assignments: Intune
    /// installs it through the dependency link).
    /// </summary>
    private async Task<IReadOnlyList<(PackageRecord Package, string AppId)>> EnsureDependenciesAsync(PackageRecord app, PublishOptions options, CancellationToken cancellationToken)
    {
        var result = new List<(PackageRecord, string)>();
        foreach (var dependency in app.DependsOn)
        {
            var package = Dependencies.Resolve(app, dependency)
                ?? throw new PackagerException($"{app.DisplayName} needs {dependency.Label}, which has no built package yet. Build dependencies from the Library first.");
            var existing = await FindDependencyAppAsync(package, dependency, cancellationToken).ConfigureAwait(false);
            if (existing is not null)
            {
                _log.Info($"Dependency {existing["displayName"]} {existing["displayVersion"]} is already in {graph.TenantName} ({IdOf(existing)}).");
                result.Add((package, IdOf(existing)));
                continue;
            }
            _log.Progress($"Publishing dependency {package.DisplayName} {package.DisplayVersion}");
            var dependencyOptions = new PublishOptions
            {
                AllowUnvalidated = options.AllowUnvalidated,
                KeepOnFailure = options.KeepOnFailure,
                RoleScopeTagIds = [.. options.RoleScopeTagIds],
            };
            var published = await new IntunePublisher(graph, _log).PublishAsync(package, dependencyOptions, cancellationToken).ConfigureAwait(false);
            result.Add((package, published.AppId));
        }
        return result;
    }

    private async Task<JsonNode?> FindDependencyAppAsync(PackageRecord package, DependencyInfo dependency, CancellationToken cancellationToken)
    {
        var filter = "beta/deviceAppManagement/mobileApps?$filter=" + Uri.EscapeDataString($"displayName eq '{Escape(package.DisplayName)}'");
        var apps = await graph.GetCollectionAsync(filter, cancellationToken: cancellationToken).ConfigureAwait(false);
        var minimum = dependency.MinimumVersion ?? package.DisplayVersion;
        return apps
            .Where(a => a?["@odata.type"]?.GetValue<string>() == "#microsoft.graph.win32LobApp")
            .Where(a => Text.CompareVersions(a!["displayVersion"]?.GetValue<string>(), minimum) >= 0)
            .Where(a => a!["publishingState"]?.GetValue<string>() is null or "published")
            .OrderByDescending(a => Text.NormalizeVersion(a!["displayVersion"]?.GetValue<string>()) ?? new Version(0, 0))
            .FirstOrDefault();
    }

    private async Task<JsonNode> WaitForFileStateAsync(string fileUri, string success, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow.AddMinutes(10);
        while (true)
        {
            var file = await graph.SendAsync(HttpMethod.Get, fileUri, cancellationToken: cancellationToken).ConfigureAwait(false);
            var state = file?["uploadState"]?.GetValue<string>() ?? string.Empty;
            if (state == success) return file!;
            if (state.Contains("Failed", StringComparison.Ordinal) || state.Contains("TimedOut", StringComparison.Ordinal) || state == "error")
                throw new PackagerException($"Intune reported upload state '{state}'.");
            if (DateTime.UtcNow > deadline) throw new PackagerException($"Timed out waiting for '{success}' (last state '{state}').");
            await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Azure Blob block upload in 6 MB blocks. The SAS URI is renewed every 7 minutes, before it expires.</summary>
    private async Task UploadBlocksAsync(string path, Func<string> sas, Func<Task> renew, CancellationToken cancellationToken)
    {
        var length = new FileInfo(path).Length;
        var total = (int)Math.Max(1, (length + ChunkSize - 1) / ChunkSize);
        var ids = new List<string>();
        var renewedAt = DateTime.UtcNow;
        var buffer = new byte[ChunkSize];
        await using var stream = Files.OpenReadShared(path);
        for (var index = 0; ; index++)
        {
            var read = await stream.ReadAtLeastAsync(buffer, ChunkSize, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            if (DateTime.UtcNow - renewedAt > TimeSpan.FromMinutes(7))
            {
                await renew().ConfigureAwait(false);
                renewedAt = DateTime.UtcNow;
            }
            var blockId = Convert.ToBase64String(Encoding.ASCII.GetBytes(index.ToString("000000", CultureInfo.InvariantCulture)));
            await PutBlobAsync(sas() + "&comp=block&blockid=" + Uri.EscapeDataString(blockId), new ReadOnlyMemory<byte>(buffer, 0, read), "application/octet-stream", blockBlob: true, cancellationToken).ConfigureAwait(false);
            ids.Add(blockId);
            _log.Progress($"Uploading block {index + 1} of {total}", (double)(index + 1) / total);
        }
        var list = "<?xml version=\"1.0\" encoding=\"utf-8\"?><BlockList>" + string.Concat(ids.Select(id => $"<Latest>{id}</Latest>")) + "</BlockList>";
        await PutBlobAsync(sas() + "&comp=blocklist", Encoding.UTF8.GetBytes(list), "application/xml", blockBlob: false, cancellationToken).ConfigureAwait(false);
    }

    private static async Task PutBlobAsync(string uri, ReadOnlyMemory<byte> data, string contentType, bool blockBlob, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Put, uri) { Content = new ReadOnlyMemoryContent(data) };
                request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
                if (blockBlob) request.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                using var response = await Http.Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode) return;
                var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                throw new HttpRequestException($"Azure Storage returned HTTP {(int)response.StatusCode}: {Http.Trim(text)}", null, response.StatusCode);
            }
            catch (Exception ex) when (attempt < 4 && !cancellationToken.IsCancellationRequested && (Http.IsTransient(ex) || ex is OperationCanceledException))
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), cancellationToken).ConfigureAwait(false);
            }
        }
    }
}

public sealed class DuplicateAppException(string message, string existingId) : PackagerException(message)
{
    public string ExistingId { get; } = existingId;
}

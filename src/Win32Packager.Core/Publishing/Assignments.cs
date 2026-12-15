using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Win32Packager.Core.Common;

namespace Win32Packager.Core.Publishing;

public enum AssignmentIntent { Required, Available, Uninstall }
public enum AssignmentTarget { Group, AllDevices, AllUsers }

/// <summary>One assignment of an app: an intent for a target, or an exclusion of a group.</summary>
public sealed partial class AssignmentSpec
{
    public AssignmentIntent Intent { get; init; }
    public AssignmentTarget Target { get; init; }
    public string? GroupId { get; set; }
    public string? GroupName { get; set; }
    /// <summary>showAll, showReboot or hideAll.</summary>
    public string Notifications { get; init; } = "showAll";
    public bool Exclude { get; init; }

    public string IntentText => Intent.ToString().ToLowerInvariant();

    public static AssignmentSpec Create(AssignmentIntent intent, AssignmentTarget target, string? group = null, string notifications = "showAll", bool exclude = false)
    {
        if (target == AssignmentTarget.Group && string.IsNullOrWhiteSpace(group)) throw new PackagerException("A group assignment needs a group ID or name.");
        if (target == AssignmentTarget.AllDevices && intent == AssignmentIntent.Available) throw new PackagerException("Intune does not support Available assignments to all devices. Use all users.");
        if (exclude && target != AssignmentTarget.Group) throw new PackagerException("Only groups can be excluded.");
        if (notifications is not "showAll" and not "showReboot" and not "hideAll") throw new PackagerException($"Unknown notification setting '{notifications}'.");
        var value = group?.Trim();
        var isId = value is not null && Guid().IsMatch(value);
        return new AssignmentSpec
        {
            Intent = intent,
            Target = target,
            GroupId = isId ? value : null,
            GroupName = isId ? null : value,
            Notifications = notifications,
            Exclude = exclude,
        };
    }

    internal string Key => $"{Target}|{(GroupId ?? GroupName)?.ToLowerInvariant()}|{Exclude}";

    public string Describe()
    {
        var name = Target switch
        {
            AssignmentTarget.AllDevices => "All devices",
            AssignmentTarget.AllUsers => "All users",
            _ => GroupName ?? GroupId ?? "?",
        };
        return Exclude ? "exclude " + name : $"{IntentText}: {name}";
    }

    public static bool IsGuid(string value) => Guid().IsMatch(value.Trim());

    [GeneratedRegex("^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$")]
    private static partial Regex Guid();
}

public static class Assignments
{
    /// <summary>Throws when one target gets two intents: Intune allows one intent per target.</summary>
    public static IReadOnlyList<AssignmentSpec> Validate(IEnumerable<AssignmentSpec> specs)
    {
        var list = specs.ToList();
        var seen = new Dictionary<string, AssignmentSpec>(StringComparer.Ordinal);
        foreach (var spec in list)
        {
            if (seen.TryGetValue(spec.Key, out var first))
                throw new PackagerException($"'{spec.GroupName ?? spec.GroupId ?? spec.Target.ToString()}' is assigned twice ({first.IntentText} and {spec.IntentText}). Intune allows one intent per target.");
            seen[spec.Key] = spec;
        }
        return list;
    }

    /// <summary>Explicit assignments win over copied ones for the same target.</summary>
    public static IReadOnlyList<AssignmentSpec> Merge(IEnumerable<AssignmentSpec> explicitSpecs, IEnumerable<AssignmentSpec> copied)
    {
        var result = new List<AssignmentSpec>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var spec in explicitSpecs.Concat(copied))
        {
            if (seen.Add(spec.Key)) result.Add(spec);
        }
        return result;
    }

    public static string Summary(IEnumerable<AssignmentSpec> specs)
    {
        var parts = specs.Select(s => s.Describe()).ToList();
        return parts.Count == 0 ? "none" : string.Join("; ", parts);
    }

    public static JsonObject Body(IEnumerable<AssignmentSpec> specs)
    {
        var items = new JsonArray();
        foreach (var spec in specs)
        {
            JsonObject target = spec.Target switch
            {
                AssignmentTarget.Group => new JsonObject
                {
                    ["@odata.type"] = spec.Exclude ? "#microsoft.graph.exclusionGroupAssignmentTarget" : "#microsoft.graph.groupAssignmentTarget",
                    ["groupId"] = spec.GroupId ?? throw new PackagerException($"Group '{spec.GroupName}' has not been resolved to an object ID."),
                },
                AssignmentTarget.AllDevices => new JsonObject { ["@odata.type"] = "#microsoft.graph.allDevicesAssignmentTarget" },
                _ => new JsonObject { ["@odata.type"] = "#microsoft.graph.allLicensedUsersAssignmentTarget" },
            };
            var item = new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.mobileAppAssignment",
                ["intent"] = spec.IntentText,
                ["target"] = target,
            };
            if (!spec.Exclude)
            {
                item["settings"] = new JsonObject
                {
                    ["@odata.type"] = "#microsoft.graph.win32LobAppAssignmentSettings",
                    ["notifications"] = spec.Notifications,
                    ["deliveryOptimizationPriority"] = "notConfigured",
                    ["installTimeSettings"] = null,
                    ["restartSettings"] = null,
                };
            }
            items.Add(item);
        }
        return new JsonObject { ["mobileAppAssignments"] = items };
    }

    /// <summary>Existing Intune assignments as specs, so a new version can carry them over. Unknown target types are reported, not copied.</summary>
    public static IReadOnlyList<AssignmentSpec> FromGraph(IEnumerable<JsonNode?> assignments, Action<string>? warn = null)
    {
        var result = new List<AssignmentSpec>();
        foreach (var assignment in assignments)
        {
            if (assignment is null) continue;
            var type = assignment["target"]?["@odata.type"]?.GetValue<string>() ?? string.Empty;
            var intentText = assignment["intent"]?.GetValue<string>() ?? "required";
            if (!Enum.TryParse<AssignmentIntent>(intentText, ignoreCase: true, out var intent)) { warn?.Invoke($"Assignment intent '{intentText}' is not copied."); continue; }
            var notifications = assignment["settings"]?["notifications"]?.GetValue<string>() ?? "showAll";
            var groupId = assignment["target"]?["groupId"]?.GetValue<string>();
            if (type.EndsWith("exclusionGroupAssignmentTarget", StringComparison.Ordinal))
                result.Add(AssignmentSpec.Create(intent, AssignmentTarget.Group, groupId, exclude: true));
            else if (type.EndsWith("groupAssignmentTarget", StringComparison.Ordinal))
                result.Add(AssignmentSpec.Create(intent, AssignmentTarget.Group, groupId, notifications));
            else if (type.EndsWith("allDevicesAssignmentTarget", StringComparison.Ordinal))
                result.Add(AssignmentSpec.Create(intent, AssignmentTarget.AllDevices, notifications: notifications));
            else if (type.EndsWith("allLicensedUsersAssignmentTarget", StringComparison.Ordinal))
                result.Add(AssignmentSpec.Create(intent, AssignmentTarget.AllUsers, notifications: notifications));
            else
                warn?.Invoke($"Assignment target type '{type}' is not copied.");
        }
        return result;
    }

    /// <summary>The newest earlier version of the same app (same name, same publisher when both are set).</summary>
    public static JsonNode? SelectSupersedeCandidate(IEnumerable<JsonNode?> apps, string displayName, string? publisher, string version, string? excludeId = null)
    {
        var current = Text.NormalizeVersion(version);
        JsonNode? best = null;
        Version? bestVersion = null;
        foreach (var candidate in apps)
        {
            if (candidate is null) continue;
            if (candidate["@odata.type"]?.GetValue<string>() != "#microsoft.graph.win32LobApp") continue;
            var id = candidate["id"]?.GetValue<string>();
            if (excludeId is not null && id == excludeId) continue;
            if (!string.Equals(candidate["displayName"]?.GetValue<string>(), displayName, StringComparison.OrdinalIgnoreCase)) continue;
            var candidatePublisher = candidate["publisher"]?.GetValue<string>();
            if (!string.IsNullOrEmpty(publisher) && !string.IsNullOrEmpty(candidatePublisher) && !candidatePublisher.Equals(publisher, StringComparison.OrdinalIgnoreCase)) continue;
            var candidateVersion = Text.NormalizeVersion(candidate["displayVersion"]?.GetValue<string>());
            if (candidateVersion is null || (current is not null && candidateVersion >= current)) continue;
            if (bestVersion is null || candidateVersion > bestVersion) { best = candidate; bestVersion = candidateVersion; }
        }
        return best;
    }

    /// <summary>
    /// One updateRelationships body for supersedence and dependencies together: the call replaces every relationship
    /// of the app, so both must be sent at once. Dependencies install automatically before the app.
    /// </summary>
    public static JsonObject RelationshipsBody(string? supersededId, string supersedenceType, IEnumerable<string> dependencyIds)
    {
        var relationships = new JsonArray();
        if (supersededId is not null)
            relationships.Add(new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.mobileAppSupersedence",
                ["targetId"] = supersededId,
                ["supersedenceType"] = supersedenceType,
            });
        foreach (var id in dependencyIds.Distinct(StringComparer.OrdinalIgnoreCase))
            relationships.Add(new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.mobileAppDependency",
                ["targetId"] = id,
                ["dependencyType"] = "autoInstall",
            });
        return new JsonObject { ["relationships"] = relationships };
    }

    public static JsonObject SupersedenceBody(string targetId, string type = "update") => new()
    {
        ["relationships"] = new JsonArray
        {
            new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.mobileAppSupersedence",
                ["targetId"] = targetId,
                ["supersedenceType"] = type,
            },
        },
    };
}

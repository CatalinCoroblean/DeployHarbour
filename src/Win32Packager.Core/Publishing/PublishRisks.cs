using Win32Packager.Core.Common;

namespace Win32Packager.Core.Publishing;

/// <summary>Publish choices the dialog asks the user to confirm a second time.</summary>
public static class PublishRisks
{
    /// <summary>
    /// Choices that reach many devices before anyone has seen the app install: a required assignment to all devices,
    /// an untested package on any required assignment, and hidden notifications on either.
    /// </summary>
    public static IReadOnlyList<string> For(bool requiredAllDevices, bool requiredGroups, bool anyUnvalidated, string notifications, int tenantCount)
    {
        var risks = new List<string>();
        var anyRequired = requiredAllDevices || requiredGroups;
        if (requiredAllDevices)
            risks.Add($"Required for all devices installs the app on every enrolled device in {Text.Count(tenantCount, "tenant")} at their next check-in. A pilot group first is safer.");
        if (anyUnvalidated && anyRequired)
            risks.Add("A package that has not passed the VM test is assigned as Required. If its install or detection is wrong, every targeted device fails.");
        if (risks.Count > 0 && notifications == "hideAll")
            risks.Add("Notifications are hidden, so users see nothing if the install fails.");
        return risks;
    }
}

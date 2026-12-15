using System.Text.Json.Nodes;
using Win32Packager.Core.Common;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Publishing;

namespace Win32Packager.Tests;

public class DeploymentReviewTests
{
    [Fact]
    public void No_tenant_and_guessed_detection_both_block_even_when_validation_is_bypassed()
    {
        var findings = DeploymentReview.Policy([new PackageRecord { DisplayName = "Pilot app" }], new PublishOptions { AllowUnvalidated = true }, 0);
        Assert.Contains(findings, f => f.Level == "Block" && f.Title == "No tenants selected");
        Assert.Contains(findings, f => f.Level == "Block" && f.Detail.Contains("Detection is a guess", StringComparison.Ordinal));
        Assert.Contains(findings, f => f.Level == "Warning" && f.Detail.Contains("without a passed VM test", StringComparison.Ordinal));
    }

    [Fact]
    public void Verified_package_and_pilot_scope_need_no_override()
    {
        var app = new PackageRecord { Detection = new() { Status = "Confirmed" }, Validation = new() { Passed = true } };
        Assert.Empty(DeploymentReview.Policy([app], new PublishOptions(), 1));
        Assert.Empty(DeploymentReview.ScopePolicy([AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "Pilot")]));
    }

    [Fact]
    public void Effective_broad_and_uninstall_assignments_are_flagged()
    {
        var findings = DeploymentReview.ScopePolicy(
        [
            AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.AllDevices, notifications: "hideAll"),
            AssignmentSpec.Create(AssignmentIntent.Uninstall, AssignmentTarget.Group, "Old version"),
        ]);
        Assert.Equal(3, findings.Count);
        Assert.All(findings, finding => Assert.Equal("Warning", finding.Level));
    }

    [Fact]
    public void Filtered_inherited_assignment_cannot_silently_become_unfiltered()
    {
        var row = new JsonObject
        {
            ["intent"] = "required",
            ["target"] = new JsonObject
            {
                ["@odata.type"] = "#microsoft.graph.allDevicesAssignmentTarget",
                ["deviceAndAppManagementAssignmentFilterType"] = "include",
                ["deviceAndAppManagementAssignmentFilterId"] = "00000000-0000-0000-0000-000000000001",
            },
        };
        Assert.Throws<PackagerException>(() => DeploymentReview.ReadInherited([row]));
    }

    [Fact]
    public void Unsupported_inherited_target_cannot_silently_disappear()
    {
        var row = new JsonObject { ["intent"] = "required", ["target"] = new JsonObject { ["@odata.type"] = "#unexpected" } };
        Assert.Throws<PackagerException>(() => DeploymentReview.ReadInherited([row]));
    }

    [Fact]
    public void Policy_set_assignment_cannot_be_copied_as_a_direct_assignment()
    {
        var row = new JsonObject
        {
            ["source"] = "policySets",
            ["intent"] = "required",
            ["target"] = new JsonObject { ["@odata.type"] = "#microsoft.graph.allDevicesAssignmentTarget" },
        };
        Assert.Throws<PackagerException>(() => DeploymentReview.ReadInherited([row]));
    }

    [Fact]
    public void Supported_inherited_assignment_keeps_its_intent_and_notifications()
    {
        var row = new JsonObject
        {
            ["intent"] = "uninstall",
            ["target"] = new JsonObject { ["@odata.type"] = "#microsoft.graph.allDevicesAssignmentTarget" },
            ["settings"] = new JsonObject { ["notifications"] = "showReboot" },
        };
        var assignment = Assert.Single(DeploymentReview.ReadInherited([row]));
        Assert.Equal(AssignmentIntent.Uninstall, assignment.Intent);
        Assert.Equal(AssignmentTarget.AllDevices, assignment.Target);
        Assert.Equal("showReboot", assignment.Notifications);
    }
}

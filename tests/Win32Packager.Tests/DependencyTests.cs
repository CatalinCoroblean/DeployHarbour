using Win32Packager.Core.Inspection;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Publishing;

namespace Win32Packager.Tests;

public class DotNetRuntimeTests
{
    [Fact]
    public void Desktop_app_runtimeconfig_needs_the_desktop_runtime()
    {
        const string json = """
            {
              "runtimeOptions": {
                "tfm": "net8.0",
                "frameworks": [
                  { "name": "Microsoft.NETCore.App", "version": "8.0.0" },
                  { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.0" }
                ]
              }
            }
            """;
        var frameworks = DotNetRuntimes.ReadRuntimeConfig(json);
        Assert.Equal(2, frameworks.Count);
        Assert.Contains(frameworks, f => f.Framework == DotNetRuntimes.WindowsDesktop && f.Version == new Version(8, 0, 0));
    }

    [Fact]
    public void Self_contained_app_needs_no_shared_runtime()
    {
        const string json = """{ "runtimeOptions": { "tfm": "net8.0", "includedFrameworks": [ { "name": "Microsoft.NETCore.App", "version": "8.0.4" } ] } }""";
        Assert.Empty(DotNetRuntimes.ReadRuntimeConfig(json));
    }

    [Fact]
    public void Single_framework_form_is_read()
    {
        const string json = """{ "runtimeOptions": { "framework": { "name": "Microsoft.AspNetCore.App", "version": "6.0.0" } } }""";
        var framework = Assert.Single(DotNetRuntimes.ReadRuntimeConfig(json));
        Assert.Equal(DotNetRuntimes.AspNetCore, framework.Framework);
    }

    [Fact]
    public void Requirement_maps_to_the_WinGet_runtime_package()
    {
        var desktop = new DotNetRequirement(DotNetRuntimes.WindowsDesktop, new Version(8, 0, 0), "x64", @"C:\App\App.runtimeconfig.json");
        Assert.Equal("Microsoft.DotNet.DesktopRuntime.8", desktop.WinGetId);
        Assert.Equal("Microsoft.DotNet.Runtime.9", new DotNetRequirement(DotNetRuntimes.NetCore, new Version(9, 0, 1), "x64", "a").WinGetId);
        Assert.Equal("Microsoft.DotNet.AspNetCore.6", new DotNetRequirement(DotNetRuntimes.AspNetCore, new Version(6, 0, 0), "x64", "a").WinGetId);
        var dependency = desktop.ToDependency();
        Assert.Equal("x64", dependency.Architecture);
        Assert.Equal("8.0.0", dependency.MinimumVersion);
        Assert.Contains("App.runtimeconfig.json", dependency.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Scan_finds_requirements_and_keeps_the_highest_version_per_major()
    {
        using var folder = new TempFolder();
        File.WriteAllText(Path.Combine(folder.Path, "Service.runtimeconfig.json"), """{ "runtimeOptions": { "frameworks": [ { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.0" } ] } }""");
        Directory.CreateDirectory(Path.Combine(folder.Path, "sub"));
        File.WriteAllText(Path.Combine(folder.Path, "sub", "Tool.runtimeconfig.json"), """{ "runtimeOptions": { "framework": { "name": "Microsoft.WindowsDesktop.App", "version": "8.0.6" } } }""");
        File.WriteAllText(Path.Combine(folder.Path, "Broken.runtimeconfig.json"), "not json");
        var requirement = Assert.Single(DotNetRuntimes.Scan([folder.Path]));
        Assert.Equal(new Version(8, 0, 6), requirement.Version);
    }

    [Fact]
    public void Installed_runtime_of_the_same_major_and_at_least_the_version_satisfies()
    {
        using var programFiles = new TempFolder();
        Directory.CreateDirectory(Path.Combine(programFiles.Path, "dotnet", "shared", DotNetRuntimes.WindowsDesktop, "8.0.11"));
        var needs8 = new DotNetRequirement(DotNetRuntimes.WindowsDesktop, new Version(8, 0, 0), "x64", "a");
        var needs9 = new DotNetRequirement(DotNetRuntimes.WindowsDesktop, new Version(9, 0, 0), "x64", "a");
        var needsNewer8 = new DotNetRequirement(DotNetRuntimes.WindowsDesktop, new Version(8, 0, 12), "x64", "a");
        var needs8x86 = new DotNetRequirement(DotNetRuntimes.WindowsDesktop, new Version(8, 0, 0), "x86", "a");
        Assert.True(DotNetRuntimes.IsInstalled(needs8, programFiles.Path, Path.Combine(programFiles.Path, "x86")));
        Assert.False(DotNetRuntimes.IsInstalled(needs9, programFiles.Path, Path.Combine(programFiles.Path, "x86")));
        Assert.False(DotNetRuntimes.IsInstalled(needsNewer8, programFiles.Path, Path.Combine(programFiles.Path, "x86")));
        Assert.False(DotNetRuntimes.IsInstalled(needs8x86, programFiles.Path, Path.Combine(programFiles.Path, "x86")));
    }

    [Fact]
    public void Apphost_machine_type_decides_the_runtime_architecture()
    {
        using var folder = new TempFolder();
        var config = Path.Combine(folder.Path, "App.runtimeconfig.json");
        File.WriteAllText(config, "{}");
        File.WriteAllBytes(Path.Combine(folder.Path, "App.exe"), FakePe(0x014C));
        Assert.Equal("x86", DotNetRuntimes.ArchitectureOf(config));
        File.WriteAllBytes(Path.Combine(folder.Path, "App.exe"), FakePe(0x8664));
        Assert.Equal("x64", DotNetRuntimes.ArchitectureOf(config));
        File.Delete(Path.Combine(folder.Path, "App.exe"));
        Assert.Equal("x64", DotNetRuntimes.ArchitectureOf(config));
    }

    private static byte[] FakePe(ushort machine)
    {
        var bytes = new byte[0x100];
        bytes[0] = (byte)'M';
        bytes[1] = (byte)'Z';
        BitConverter.GetBytes(0x80).CopyTo(bytes, 0x3C);
        bytes[0x80] = (byte)'P';
        bytes[0x81] = (byte)'E';
        BitConverter.GetBytes(machine).CopyTo(bytes, 0x84);
        return bytes;
    }
}

public class DependencyListTests
{
    [Fact]
    public void Merge_keeps_one_entry_per_package_and_architecture_with_the_highest_minimum()
    {
        var list = new List<DependencyInfo>();
        Assert.True(Dependencies.Merge(list, new DependencyInfo { Name = "a", WinGetId = "Microsoft.DotNet.DesktopRuntime.8", MinimumVersion = "8.0.0" }));
        Assert.False(Dependencies.Merge(list, new DependencyInfo { Name = "a", WinGetId = "microsoft.dotnet.desktopruntime.8", MinimumVersion = "8.0.0" }));
        Assert.True(Dependencies.Merge(list, new DependencyInfo { Name = "a", WinGetId = "Microsoft.DotNet.DesktopRuntime.8", MinimumVersion = "8.0.5" }));
        Assert.True(Dependencies.Merge(list, new DependencyInfo { Name = "a", WinGetId = "Microsoft.DotNet.DesktopRuntime.8", Architecture = "x86", MinimumVersion = "8.0.0" }));
        Assert.Equal(2, list.Count);
        Assert.Equal("8.0.5", list[0].MinimumVersion);
    }

    [Fact]
    public void Library_build_is_used_only_when_it_matches_id_architecture_and_version()
    {
        PackageRecord Built(string id, string arch, string version) => new()
        {
            DisplayName = id, DisplayVersion = version, Architecture = arch, Folder = $@"C:\Packages\{id}_{version}_{arch}",
            Source = new SourceInfo { WingetId = id },
        };
        var records = new[]
        {
            Built("Microsoft.DotNet.DesktopRuntime.8", "x64", "8.0.4"),
            Built("Microsoft.DotNet.DesktopRuntime.8", "x64", "8.0.11"),
            Built("Microsoft.DotNet.DesktopRuntime.8", "x86", "8.0.20"),
            Built("Microsoft.DotNet.DesktopRuntime.9", "x64", "9.0.1"),
        };
        var needed = new DependencyInfo { WinGetId = "Microsoft.DotNet.DesktopRuntime.8", Architecture = "x64", MinimumVersion = "8.0.5" };
        Assert.Equal("8.0.11", Dependencies.FindInLibrary(records, needed)!.DisplayVersion);
        needed.MinimumVersion = "8.0.12";
        Assert.Null(Dependencies.FindInLibrary(records, needed));
    }

    [Fact]
    public void Relationships_body_sends_supersedence_and_auto_install_dependencies_together()
    {
        var body = Assignments.RelationshipsBody("old-app", "update", ["runtime-app", "RUNTIME-APP"]);
        var relationships = body["relationships"]!.AsArray();
        Assert.Equal(2, relationships.Count);
        Assert.Equal("#microsoft.graph.mobileAppSupersedence", relationships[0]!["@odata.type"]!.GetValue<string>());
        Assert.Equal("#microsoft.graph.mobileAppDependency", relationships[1]!["@odata.type"]!.GetValue<string>());
        Assert.Equal("autoInstall", relationships[1]!["dependencyType"]!.GetValue<string>());
        Assert.Single(Assignments.RelationshipsBody(null, "update", ["x"])["relationships"]!.AsArray());
    }
}

public class PublishRelationshipTests
{
    private static GraphException Failure() => new(System.Net.HttpStatusCode.BadRequest, "Test failure", "badRequest");

    [Fact]
    public async Task Relationship_failure_does_not_send_the_assignment()
    {
        var calls = new List<string>();
        var result = await IntunePublisher.ApplyRelationshipsAndAssignmentsAsync(
            () => { calls.Add("link"); return Task.FromException(Failure()); },
            () => { calls.Add("assign"); return Task.CompletedTask; },
            _ => calls.Add("relationship warning"),
            _ => calls.Add("assignment warning"));

        Assert.Equal((false, false), result);
        Assert.Equal(new[] { "link", "relationship warning" }, calls);
    }

    [Fact]
    public async Task Assignments_follow_successful_relationships()
    {
        var calls = new List<string>();
        var result = await IntunePublisher.ApplyRelationshipsAndAssignmentsAsync(
            () => { calls.Add("link"); return Task.CompletedTask; },
            () => { calls.Add("assign"); return Task.CompletedTask; },
            _ => calls.Add("relationship warning"),
            _ => calls.Add("assignment warning"));

        Assert.Equal((true, true), result);
        Assert.Equal(new[] { "link", "assign" }, calls);
    }

    [Fact]
    public async Task An_app_without_relationships_can_still_be_assigned()
    {
        var calls = new List<string>();
        var result = await IntunePublisher.ApplyRelationshipsAndAssignmentsAsync(
            null, () => { calls.Add("assign"); return Task.CompletedTask; },
            _ => calls.Add("relationship warning"), _ => calls.Add("assignment warning"));

        Assert.Equal((false, true), result);
        Assert.Equal("assign", Assert.Single(calls));
    }

    [Fact]
    public async Task Failed_assignment_is_not_recorded_as_applied()
    {
        var warnings = new List<GraphException>();
        var result = await IntunePublisher.ApplyRelationshipsAndAssignmentsAsync(
            () => Task.CompletedTask, () => Task.FromException(Failure()), warnings.Add, warnings.Add);
        Assert.Equal((true, false), result);
        Assert.Equal("badRequest", Assert.Single(warnings).Code);
    }
}

internal sealed class TempFolder : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "w32p-test-" + Guid.NewGuid().ToString("N"));
    public TempFolder() => Directory.CreateDirectory(Path);
    public void Dispose() { try { Directory.Delete(Path, recursive: true); } catch (IOException) { } }
}

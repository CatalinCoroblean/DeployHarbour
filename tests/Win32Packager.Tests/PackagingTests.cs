using System.IO.Compression;
using System.Text.Json.Nodes;
using Win32Packager.Core.Common;
using Win32Packager.Core.Library;
using Win32Packager.Core.Packaging;
using Win32Packager.Core.Publishing;

namespace Win32Packager.Tests;

public class IntuneWinTests
{
    private static string MakeSource(TempDirectory temp)
    {
        var source = Directory.CreateDirectory(temp.Combine("Source")).FullName;
        File.WriteAllBytes(Path.Combine(source, "setup.exe"), [0x4D, 0x5A, .. Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7))]);
        Directory.CreateDirectory(Path.Combine(source, "sub"));
        File.WriteAllText(Path.Combine(source, "sub", "config.ini"), "[x]\r\ny=1");
        return source;
    }

    [Fact]
    public void Builds_a_package_that_verifies_end_to_end()
    {
        using var temp = new TempDirectory();
        var source = MakeSource(temp);
        var output = temp.Combine("out", "App.intunewin");
        var result = IntuneWin.Create(source, "setup.exe", output, "Test App");
        Assert.True(File.Exists(output));
        Assert.Equal(64, result.Sha256.Length);
        var check = IntuneWin.Verify(output);
        Assert.True(check.Passed, string.Join("; ", check.Failures));
        Assert.Contains("sub/config.ini", check.Entries);
        Assert.Contains("setup.exe", check.Entries);
    }

    [Fact]
    public void Detection_xml_carries_what_Graph_needs()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("App.intunewin");
        IntuneWin.Create(MakeSource(temp), "setup.exe", output, "Test App");
        using var content = IntuneWin.Open(output);
        Assert.Equal("ProfileVersion1", content.Encryption.ProfileIdentifier);
        Assert.Equal("SHA256", content.Encryption.FileDigestAlgorithm);
        Assert.Equal(32, Convert.FromBase64String(content.Encryption.EncryptionKey).Length);
        Assert.Equal(16, Convert.FromBase64String(content.Encryption.InitializationVector).Length);
        Assert.Equal("setup.exe", content.SetupFile);
        Assert.True(content.UnencryptedContentSize > 0);
        Assert.True(content.EncryptedSize > content.UnencryptedContentSize - 16);
    }

    [Fact]
    public void A_changed_byte_fails_verification()
    {
        using var temp = new TempDirectory();
        var output = temp.Combine("App.intunewin");
        IntuneWin.Create(MakeSource(temp), "setup.exe", output, "Test App");
        // Flip one byte of the encrypted content inside the outer zip.
        using (var zip = ZipFile.Open(output, ZipArchiveMode.Update))
        {
            var entry = zip.GetEntry("IntuneWinPackage/Contents/IntunePackage.intunewin")!;
            byte[] data;
            using (var read = entry.Open()) { using var copy = new MemoryStream(); read.CopyTo(copy); data = copy.ToArray(); }
            data[100] ^= 0xFF;
            entry.Delete();
            using var write = zip.CreateEntry("IntuneWinPackage/Contents/IntunePackage.intunewin", CompressionLevel.NoCompression).Open();
            write.Write(data);
        }
        var check = IntuneWin.Verify(output);
        Assert.False(check.Passed);
        Assert.Contains(check.Failures, f => f.Contains("HMAC", StringComparison.Ordinal) || f.Contains("Mac", StringComparison.Ordinal));
    }

    [Fact]
    public void Setup_file_must_be_inside_the_source_folder()
    {
        using var temp = new TempDirectory();
        var source = MakeSource(temp);
        Assert.Throws<PackagerException>(() => IntuneWin.Create(source, @"..\setup.exe", temp.Combine("a.intunewin")));
        Assert.Throws<PackagerException>(() => IntuneWin.Create(source, "setup.exe", Path.Combine(source, "a.intunewin")));
    }
}

public class ScriptTemplateTests
{
    [Fact]
    public void Install_script_embeds_the_tested_runtime_and_literal_values()
    {
        var script = ScriptTemplates.Install("O'Brien Tools", "sub/setup.exe", "/S /D=\"C:\\Program Files\\x\"", "O'Brien Tools*");
        Assert.Contains("$AppName = 'O''Brien Tools'", script, StringComparison.Ordinal);
        Assert.Contains("$SetupFile = 'sub\\setup.exe'", script, StringComparison.Ordinal);
        Assert.Contains("function Invoke-ProcessAndWait {", script, StringComparison.Ordinal);
        Assert.Contains("function Find-InstalledApplication {", script, StringComparison.Ordinal);
        Assert.Contains("Sysnative", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__RELAUNCH__", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__LOG__", script, StringComparison.Ordinal);
        Assert.DoesNotContain("__INVOKE__", script, StringComparison.Ordinal);
        Assert.DoesNotContain("\n", script.Replace("\r\n", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_that_looks_like_a_placeholder_is_never_replaced()
    {
        var script = ScriptTemplates.Install("__LOG__ App", "setup.exe", "__INVOKE__", "x*");
        Assert.Contains("$AppName = '__LOG__ App'", script, StringComparison.Ordinal);
        Assert.Contains("$Arguments = '__INVOKE__'", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Uninstall_and_detection_scripts_contain_their_helpers()
    {
        var uninstall = ScriptTemplates.Uninstall("App", "App*", "nullsoft", "/S");
        Assert.Contains("function Split-UninstallString {", uninstall, StringComparison.Ordinal);
        Assert.Contains("function Join-CommandArguments {", uninstall, StringComparison.Ordinal);
        Assert.Contains("'Au_', 'Un_A'", uninstall, StringComparison.Ordinal);
        var detection = ScriptTemplates.Detection("App", "App*", "1.2");
        Assert.Contains("function ConvertTo-NormalizedVersion {", detection, StringComparison.Ordinal);
        Assert.Contains("$MinimumVersion = '1.2'", detection, StringComparison.Ordinal);
        Assert.EndsWith("exit 1\r\n", detection, StringComparison.Ordinal);
    }

    [Fact]
    public void Header_cannot_be_closed_early_by_the_app_name()
        => Assert.Contains("Application : Bad # > Name", ScriptTemplates.Detection("Bad #> Name", "x", ""), StringComparison.Ordinal);
}

public class PackageRecordTests
{
    // An App.json as the PowerShell version 2.3 wrote it, including a PascalCase signature object and an unknown field.
    private const string LegacyJson = """
        {
          "schemaVersion": 1,
          "displayName": "NoAutoIcon",
          "publisher": "Simon Tatham",
          "displayVersion": "0.83.0.0",
          "intuneWinFile": "PuTTY_0.83.0.0.intunewin",
          "setupFile": "putty-64bit-0.83-installer.msi",
          "installCommandLine": "msiexec /i \"putty-64bit-0.83-installer.msi\" /qn /norestart",
          "uninstallCommandLine": "msiexec /x {11111111-2222-3333-4444-555555555555} /qn /norestart",
          "installContext": "system",
          "returnCodes": [ { "returnCode": 0, "type": "success" }, { "returnCode": 3010, "type": "softReboot" } ],
          "architecture": "x64",
          "detection": { "type": "msiProductCode", "status": "Confirmed", "productCode": "{11111111-2222-3333-4444-555555555555}" },
          "source": {
            "type": "winget", "wingetId": "PuTTY.PuTTY", "wingetVersion": "0.83.0.0",
            "signature": { "Status": "Valid", "CommonName": "Simon Tatham", "Thumbprint": "AB" },
            "msi": { "ProductName": "PuTTY release 0.83 (64-bit)", "ALLUSERS": "1" }
          },
          "build": { "toolVersion": "2.3.0", "intuneWinSha256": "00", "builtAtUtc": "2026-11-01T10:00:00Z" },
          "buildParameters": { "Scope": "machine", "DisplayName": "PuTTY", "ExpectedPublisher": [ "Simon Tatham" ] },
          "publish": { "appId": "abc", "tenantId": "t1", "publishedAtUtc": "2026-11-02T10:00:00Z" },
          "futureField": { "kept": true }
        }
        """;

    private static PackageRecord Write(TempDirectory temp)
    {
        File.WriteAllText(temp.Combine(PackageRecord.FileName), LegacyJson);
        return PackageRecord.Load(temp.Path);
    }

    [Fact]
    public void Reads_records_written_by_version_2()
    {
        using var temp = new TempDirectory();
        var record = Write(temp);
        Assert.Equal("Simon Tatham", record.Source.Signature!.CommonName);
        Assert.True(record.Source.Signature.IsValid);
        Assert.Equal("1", record.Source.Msi!.ALLUSERS);
        Assert.Equal("softReboot", record.ReturnCodeType(3010));
        Assert.Equal("failed", record.ReturnCodeType(1));
        Assert.Single(record.AllPublications);
    }

    [Fact]
    public void Repairs_the_NoAutoIcon_name_from_the_build_parameters()
    {
        using var temp = new TempDirectory();
        Assert.Equal("PuTTY", Write(temp).DisplayName);
    }

    [Fact]
    public void Unknown_fields_survive_a_save()
    {
        using var temp = new TempDirectory();
        var record = Write(temp);
        record.Save();
        var saved = JsonNode.Parse(File.ReadAllText(temp.Combine(PackageRecord.FileName)))!;
        Assert.True(saved["futureField"]!["kept"]!.GetValue<bool>());
        Assert.Equal("Simon Tatham", saved["buildParameters"]!["ExpectedPublisher"]![0]!.GetValue<string>());
    }

    [Fact]
    public void An_update_keeps_the_choices_and_the_signer_of_the_earlier_build()
    {
        using var temp = new TempDirectory();
        var request = PackageLibrary.RebuildRequest(Write(temp), @"C:\Packages", null);
        Assert.Equal(BuildSourceKind.Auto, request.Kind);
        Assert.Equal("PuTTY.PuTTY", request.KnownWinGetId);
        Assert.Equal("PuTTY", request.DisplayName);
        Assert.Equal(new[] { "Simon Tatham" }, request.ExpectedPublisher);
    }
}

public class AssignmentTests
{
    [Fact]
    public void One_target_cannot_have_two_intents()
    {
        var specs = new[]
        {
            AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "SG-App"),
            AssignmentSpec.Create(AssignmentIntent.Available, AssignmentTarget.Group, "sg-app"),
        };
        Assert.Throws<PackagerException>(() => Assignments.Validate(specs));
    }

    [Fact]
    public void Available_to_all_devices_is_refused() =>
        Assert.Throws<PackagerException>(() => AssignmentSpec.Create(AssignmentIntent.Available, AssignmentTarget.AllDevices));

    [Fact]
    public void A_guid_is_treated_as_a_group_id_and_a_name_as_a_name()
    {
        Assert.Equal("11111111-2222-3333-4444-555555555555", AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "11111111-2222-3333-4444-555555555555").GroupId);
        Assert.Equal("SG-App", AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "SG-App").GroupName);
    }

    [Fact]
    public void Body_has_the_Graph_shape_and_exclusions_carry_no_settings()
    {
        var body = Assignments.Body(
        [
            AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "11111111-2222-3333-4444-555555555555", "hideAll"),
            AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "22222222-2222-3333-4444-555555555555", exclude: true),
            AssignmentSpec.Create(AssignmentIntent.Available, AssignmentTarget.AllUsers),
        ]);
        var items = body["mobileAppAssignments"]!.AsArray();
        Assert.Equal(3, items.Count);
        Assert.Equal("#microsoft.graph.groupAssignmentTarget", items[0]!["target"]!["@odata.type"]!.GetValue<string>());
        Assert.Equal("hideAll", items[0]!["settings"]!["notifications"]!.GetValue<string>());
        Assert.Equal("#microsoft.graph.exclusionGroupAssignmentTarget", items[1]!["target"]!["@odata.type"]!.GetValue<string>());
        Assert.Null(items[1]!["settings"]);
        Assert.Equal("#microsoft.graph.allLicensedUsersAssignmentTarget", items[2]!["target"]!["@odata.type"]!.GetValue<string>());
    }

    [Fact]
    public void Unresolved_group_names_cannot_be_sent()
        => Assert.Throws<PackagerException>(() => Assignments.Body([AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "SG-App")]));

    [Fact]
    public void Copied_assignments_never_override_explicit_ones()
    {
        var explicitSpecs = new[] { AssignmentSpec.Create(AssignmentIntent.Uninstall, AssignmentTarget.Group, "11111111-2222-3333-4444-555555555555") };
        var copied = Assignments.FromGraph(JsonNode.Parse("""
            [
              { "intent": "required", "target": { "@odata.type": "#microsoft.graph.groupAssignmentTarget", "groupId": "11111111-2222-3333-4444-555555555555" } },
              { "intent": "required", "target": { "@odata.type": "#microsoft.graph.allDevicesAssignmentTarget" }, "settings": { "notifications": "showReboot" } },
              { "intent": "required", "target": { "@odata.type": "#microsoft.graph.someNewTarget" } }
            ]
            """)!.AsArray());
        var merged = Assignments.Merge(explicitSpecs, copied);
        Assert.Equal(2, merged.Count);
        Assert.Equal(AssignmentIntent.Uninstall, merged[0].Intent);
        Assert.Equal("showReboot", merged[1].Notifications);
    }

    [Fact]
    public void Supersedes_the_newest_earlier_version_of_the_same_app()
    {
        var apps = JsonNode.Parse("""
            [
              { "@odata.type": "#microsoft.graph.win32LobApp", "id": "a", "displayName": "PuTTY", "publisher": "Simon Tatham", "displayVersion": "0.81" },
              { "@odata.type": "#microsoft.graph.win32LobApp", "id": "b", "displayName": "PuTTY", "publisher": "Simon Tatham", "displayVersion": "0.82" },
              { "@odata.type": "#microsoft.graph.win32LobApp", "id": "c", "displayName": "PuTTY", "publisher": "Simon Tatham", "displayVersion": "0.83" },
              { "@odata.type": "#microsoft.graph.win32LobApp", "id": "d", "displayName": "PuTTY", "publisher": "Someone Else", "displayVersion": "0.82.5" },
              { "@odata.type": "#microsoft.graph.winGetApp", "id": "e", "displayName": "PuTTY", "displayVersion": "0.82.9" }
            ]
            """)!.AsArray();
        Assert.Equal("b", Assignments.SelectSupersedeCandidate(apps, "PuTTY", "Simon Tatham", "0.83")!["id"]!.GetValue<string>());
        Assert.Null(Assignments.SelectSupersedeCandidate(apps, "PuTTY", "Simon Tatham", "0.80"));
    }

    [Fact]
    public void Summary_reads_like_the_portal() =>
        Assert.Equal("required: SG-App; exclude SG-Pilot; available: All users", Assignments.Summary(
        [
            AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "SG-App"),
            AssignmentSpec.Create(AssignmentIntent.Required, AssignmentTarget.Group, "SG-Pilot", exclude: true),
            AssignmentSpec.Create(AssignmentIntent.Available, AssignmentTarget.AllUsers),
        ]));
}

public class PublishBodyTests
{
    private static PackageRecord Record(string architecture, string detection) => new()
    {
        DisplayName = "App",
        Publisher = "Vendor",
        DisplayVersion = "1.0",
        IntuneWinFile = "App_1.0.intunewin",
        SetupFile = "setup.exe",
        InstallCommandLine = "powershell.exe -File .\\install.ps1",
        UninstallCommandLine = "powershell.exe -File .\\uninstall.ps1",
        Architecture = architecture,
        ReturnCodes = [.. ReturnCodeEntry.Standard],
        Detection = detection == "msi"
            ? new DetectionInfo { Type = "msiProductCode", Status = "Confirmed", ProductCode = "{X}" }
            : new DetectionInfo { Type = "script", Status = "Confirmed", ScriptFile = "Detection.ps1" },
    };

    [Theory]
    [InlineData("x64", "applicableArchitectures", "x64")]
    [InlineData("x86", "applicableArchitectures", "x86,x64")]
    [InlineData("arm64", "allowedArchitectures", "arm64")]
    public void Architecture_maps_to_the_Intune_property(string architecture, string property, string value)
        => Assert.Equal(value, IntunePublisher.AppBody(Record(architecture, "msi"), null)[property]!.GetValue<string>());

    [Fact]
    public void Script_detection_carries_the_script_and_says_when_it_is_not_validated()
    {
        var body = IntunePublisher.AppBody(Record("x64", "script"), "U0NSSVBU");
        var rule = body["rules"]![0]!;
        Assert.Equal("#microsoft.graph.win32LobAppPowerShellScriptRule", rule["@odata.type"]!.GetValue<string>());
        Assert.Equal("U0NSSVBU", rule["scriptContent"]!.GetValue<string>());
        Assert.Contains("NOT VALIDATED", body["notes"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(5, body["returnCodes"]!.AsArray().Count);
    }
}

public class PublishRiskTests
{
    [Fact]
    public void Pilot_group_with_a_tested_package_needs_no_confirmation()
    {
        Assert.Empty(Win32Packager.Core.Publishing.PublishRisks.For(requiredAllDevices: false, requiredGroups: true, anyUnvalidated: false, notifications: "hideAll", tenantCount: 1));
    }

    [Fact]
    public void Available_only_assignments_need_no_confirmation_even_untested()
    {
        Assert.Empty(Win32Packager.Core.Publishing.PublishRisks.For(requiredAllDevices: false, requiredGroups: false, anyUnvalidated: true, notifications: "showAll", tenantCount: 1));
    }

    [Fact]
    public void Untested_to_all_devices_with_hidden_notifications_lists_every_risk()
    {
        var risks = Win32Packager.Core.Publishing.PublishRisks.For(requiredAllDevices: true, requiredGroups: false, anyUnvalidated: true, notifications: "hideAll", tenantCount: 2);
        Assert.Equal(3, risks.Count);
        Assert.Contains("2 tenants", risks[0], StringComparison.Ordinal);
    }
}

# DeployHarbour operator guide

[← Project overview](../README.md) · [Licence](../LICENSE)

```mermaid
flowchart LR
    A["Find a stable installer"] --> B["Verify and package"]
    B --> C["Test on a disposable VM"]
    C --> R["Review tenant and pilot assignments"]
    R --> D["Confirm and upload to Intune"]
    D --> E["Link dependencies and supersedence"]
    E --> F["Apply assignments"]
    E -- "Link failed" --> G["Leave app unassigned"]
```

## Quick start

1. **Build the app.** Follow [Building the public edition](#building-the-public-edition) on Windows x64. This preview is distributed as source.
2. **Build a package.** On **Home**, type an app name such as `7-Zip` and choose **Search** to review the source and version, or **Build** to use the best match. Find the result in **Library**.
3. **Prove the install.** Open DeployHarbour on a clean, disposable Windows VM, point it at the package library, then select **VM test**. This runs the actual installer and uninstaller on the machine running DeployHarbour, not on a remote VM.
4. **Publish to a pilot group.** Use **Review deployment** to check package evidence, tenant, and configured assignments before publishing. Start with a small group and confirm the install and detection on an enrolled test device before widening the assignment.

DeployHarbour is the new name for Win32Packager. It keeps the existing package library and settings. The C#/.NET 10 Windows app can also read package libraries created by the 2.3.2 PowerShell version.

## Production rollout checklist

DeployHarbour separates **package evidence**, **the configured Intune rollout**, and **what actually happens on a managed device**. An installer exit code of zero, a successful upload, and a detected installation are three different results.

| Before you | Check |
| --- | --- |
| **Trust the package** | In a disposable VM, test a clean install and, for an update, an upgrade from the version already deployed. Match the intended Intune install context (System or User) when validating on enrolled pilot devices. Confirm detection is false before install, true after install or upgrade, and false after uninstall. Check that detection identifies the intended version, not just the presence of the app. Test the reboot path if the installer can request one. |
| **Approve the assignments** | Confirm the tenant, assignment intent (Required, Available, or Uninstall), included and excluded groups, and any filters. Do not use a device-group exclusion to offset a user-group inclusion, or the reverse. Deployment Review is read-only: it shows configured targets, not a count of impacted endpoints. Group membership, filters and device requirements still affect delivery. If the review blocks an unsupported filter or rollout setting, keep the app unassigned until you can reproduce and verify that scope in Intune. |
| **Supersede an existing app** | Verify the exact older app and decide whether to let the new installer upgrade it in place or tell Intune to uninstall it first. Test the chosen path with the old app installed, including settings and data retention where relevant. Keep a known-good recovery package and test recovery before broad deployment. Removing a Required assignment does not undo installations that have already succeeded. |
| **Widen beyond the pilot** | Check both a representative enrolled device that should receive the app and one that should not. In Intune, inspect device install status and investigate unexpected failures, restarts or targeting. When a result differs from the VM test, check the Intune Management Extension logs for applicability, installer return code and detection. Pause rollout until you understand the discrepancy. |

For the Intune-side behaviour, see Microsoft Learn: [Win32 app settings and detection](https://learn.microsoft.com/en-us/intune/app-management/deployment/add-win32), [assignment scope](https://learn.microsoft.com/en-us/intune/app-management/deployment/configure-assignment-scope), [supersedence](https://learn.microsoft.com/en-us/mem/intune/apps/apps-win32-supersedence), and [Win32 troubleshooting](https://learn.microsoft.com/en-us/intune/app-management/deployment/troubleshoot-win32).

### What has been verified

The public Windows CI builds the app, runs automated tests, and launches the UI self-test in light and dark mode. That does not verify a live Intune deployment or a released in-app update end to end. This is a source preview: use a test tenant and enrolled pilot devices to validate your own deployment before using it in production. There is no official public executable.

## What is in the box

| Part | What it is |
|---|---|
| `DeployHarbour.exe` | One self-contained file. No .NET runtime, no PowerShell modules, nothing to install. |
| `src/Win32Packager.Core` | The engine: sources, inspection, packaging, VM test, Graph publishing. No UI code. |
| `src/Win32Packager.App` | The WPF window. |
| `src/Win32Packager.Core/Resources/DeviceRuntime.ps1` | The PowerShell that runs on devices (install, uninstall, detection). Intune runs PowerShell, so this part stays PowerShell 5.1. |
| `tests/Win32Packager.Tests` | xUnit tests for the engine. |
| `tests/DeviceRuntime.Tests.ps1` | Pester tests for the device scripts, run in Windows PowerShell 5.1. |
| `.github/workflows/build.yml` | Builds, runs automated tests, and exercises the Windows user interface. |

## Build

GitHub Actions builds with warnings as errors, runs xUnit and Pester, and starts the compiled Windows app with `--selftest` to exercise pages and dialogs in both themes. Public executable uploads remain disabled until the distribution checks below are met.

## Releases

Once the [public distribution checks](#building-the-public-edition) are met, maintainers can publish a release in either of two ways:

* On GitHub: **Releases > Draft a new release**, type a new tag such as `v3.1.0` (choose **Create new tag on publish**, target `main`), and **Publish release**. Once all checks pass, the workflow attaches the executable and checksum.
* From git: `git tag v3.1.0` then `git push origin v3.1.0`.

The tag sets the version shown in the app and written into generated scripts. The workflow runs the Windows tests and UI self-test. When public distribution is explicitly enabled and the release checks pass, it attaches the executable, its SHA-256 checksum and the required third-party notices.

To sign the exe, add 2 repository secrets under **Settings > Secrets and variables > Actions**: `SIGNING_CERT_PFX_BASE64` (the code-signing `.pfx`, base64-encoded) and `SIGNING_CERT_PASSWORD`. The workflow signs and timestamps the executable when those secrets are configured. Signing supports publisher-based App Control or AppLocker rules, but does not guarantee that SmartScreen will never prompt. Without the secrets, tag builds warn that the executable is unsigned.

On a workstation, with the .NET 10 SDK:

```powershell
dotnet test tests/Win32Packager.Tests
dotnet publish src/Win32Packager.App -c Release -r win-x64 --self-contained -p:DeployHarbourUpdateChannel=Public -p:PublishSingleFile=true -o publish
.\publish\DeployHarbour.exe --selftest; $LASTEXITCODE   # 0 = every screen loads
```

## Using it

| Page | What it does |
|---|---|
| Home | Type a name, then **Build** (finds the best match and builds it) or **Search** (results from both sources with Review, Add to batch and Build now). Dashboard tiles, update alerts with **Build update**, recent results. |
| New package | Every option for one package: from a name, a WinGet ID, a Chocolatey ID, a GitHub repository, an HTTPS download link or an installer file. Choosing a file inspects it first: technology, signer, product details, suggested switches. |
| Batch | Many apps at once: names, `winget:Id`, `choco:id` or file paths, one per line. They build one after another; a failure does not stop the rest. |
| Library | Every built package with its state (validated, published, update available). VM test, Publish (several packages to several tenants), Build update, Rebuild, Delete. |
| Activity | Everything that happened, filterable; the queue; daily log files kept 60 days. |
| Settings | Library folder, architecture, language, script signing, app registration, device code sign-in, session-only GitHub token, theme, environment check. |

Work runs in a queue, one job at a time, with progress and **Stop** in the status bar. Closing the window while work runs asks first.

## Sources and the newest stable version

Building by name asks every source and builds the highest stable version found:

| Source | What it uses | Integrity check |
|---|---|---|
| WinGet | The community manifest | SHA-256 in the manifest |
| Vendor (Evergreen) | The vendor's own update API or download feed, through the [Evergreen](https://github.com/EUCPilots/evergreen-module) PowerShell module | SHA-256 where the vendor publishes it, otherwise a valid signature is required |
| GitHub releases | `releases/latest` of the vendor's repository (drafts and pre-releases excluded) | GitHub asset digest (SHA-256) where present, otherwise a valid signature is required |
| Chocolatey | The community package | Package SHA-512 and the installer checksum |
| Catalogue | Your own entries in Settings: a GitHub repository, or an HTTPS link that always serves the newest installer | As above; a link entry must name its signer |

Rules:

* Pre-release channels (beta, dev, canary, preview, insider, nightly, RC and similar) are never used.
* On equal versions the stronger integrity check wins: WinGet, then hashed vendor, hashed GitHub, unhashed vendor, unhashed GitHub, Chocolatey.
* If the chosen source fails (download, hash, signature), the next candidate is tried. A signer change from an earlier build still stops the build.
* There is no general web search for download pages. Look-alike download sites are a known malware route; only the sources above are used.
* Evergreen is downloaded from the PowerShell Gallery to `%LOCALAPPDATA%\Win32Packager\Modules` on first use (`www.powershellgallery.com` must be reachable). It is kept out of Documents because OneDrive Known Folder Move can leave a module there partly synced. A damaged copy is removed and downloaded again; without Gallery access, a working machine-wide copy is used. Its app library refreshes once every 24 hours. Turn vendor sources off in Settings to use WinGet and Chocolatey only.

## Dependencies

Some apps need another app on the device first, most often a .NET runtime. Without it the app installs but does not start: Windows shows "You must install or update .NET to run this application".

* **Found from the WinGet manifest:** its PackageDependencies are recorded at build time.
* **Found by the VM test:** after the install, the test reads the `*.runtimeconfig.json` files the installer put down. Each shared runtime they name (.NET Runtime, .NET Desktop Runtime, ASP.NET Core Runtime, with major version and architecture) is recorded as a dependency. If this machine does not have it, the test fails with the runtime named.
* **Built:** each dependency is built as its own package from WinGet (for example `Microsoft.DotNet.DesktopRuntime.8`), or a matching build already in the library is used. This happens after a build or a VM test, and from **Library > Build dependencies**.
* **Tested:** the VM test installs missing dependencies first, as Intune does. A dependency that installs and is detected this way is marked as tested.
* **Published:** each dependency is published to the tenant without assignments, or an app already there with the same name and at least the version needed is reused. It is then linked to the app as an Intune dependency set to install automatically, in the same call as supersedence.

A package with a dependency that has no built package cannot be tested or published.

## Safety rules

* Downloads must match the published hash (WinGet SHA-256; Chocolatey package SHA-512 and the installer checksum in the package script). A mismatch deletes the file and stops.
* The installer must carry a valid Authenticode signature. An unsigned installer whose hash was verified is built only after **Build without signature**.
* The signer is pinned per app after the first build; a later build signed by anyone else stops.
* Silent switches are never invented. Unknown technologies get the suggested switches only after confirmation, and the VM test must prove them.
* A guessed detection rule is never published. The VM test learns the real Apps and Features entry.
* Chocolatey package scripts are read, never run. Only literal values, known variables and files inside the package are resolved.
* **Deployment Review** shows local build, detection and VM evidence alongside the resolved rollout for each selected Intune tenant. It uses Graph reads only and pins the reviewed group IDs, earlier app ID and configured assignments to the publish job. Broad or uninstall assignments, hidden notifications and unvalidated packages require an explicit acknowledgement. If the earlier app uses assignment filters or custom rollout settings that cannot be copied safely, the review blocks rather than broadening the rollout.
* Publishing refuses an unvalidated package unless allowed, re-verifies the `.intunewin` hash and encryption, checks groups, duplicates and the superseded app before anything is created, and deletes a half-created app if the upload fails.
* If Intune rejects a requested dependency or supersedence link, the uploaded app is left unassigned. Fix the relationships before assigning it in Intune.
* GitHub tokens live in memory for the session only.

## What 3.0 handles that 2.x could not

* Compile-time checking: the defects of 2.3 (NoAutoIcon name, `$null` paths, the moving search box, blank list icons) are of a kind the compiler or the UI self-test now catches.
* No PowerShell module dependencies on the packaging machine (powershell-yaml, Microsoft.Graph.Authentication); no execution policy or Constrained Language Mode problems for the tool itself.
* MSI files are read through msi.dll and closed at once, so the installer is never left locked.
* Sign-in with MSAL: browser sign-in with MFA and Conditional Access, device code as a fallback, tokens cached per user with DPAPI. Several tenants at once.
* Downloads detect stalled connections, short reads and Retry-After, through the system proxy with the user's credentials.

## Reading a 2.x library

Point **Settings > Library folder** at the 2.x output folder. App.json files from 2.x load as they are, names written as `NoAutoIcon` by 2.0 to 2.3.1 are repaired on load, and unknown fields are kept when a record is saved.

## Sign-in

The default client is Microsoft Graph Command Line Tools (`14d82eec-204b-4c2f-b7e8-296a70dab67e`), the app `Connect-MgGraph` uses. A tenant that consented to Microsoft Graph PowerShell for these permissions needs no new consent. An organisation with its own app registration enters its client ID in Settings; it needs the delegated permissions `DeviceManagementApps.ReadWrite.All`, `Group.ReadBasic.All` and `User.Read`, and `http://localhost` as a mobile and desktop redirect URI.

## Updating DeployHarbour

Open **Settings → DeployHarbour updates → Check for updates**. The installed build determines its update channel:

| Edition | Source | First-time setup |
|---|---|---|
| Private (default for local builds) | The original private repository | Install [GitHub CLI](https://cli.github.com/), then run `gh auth login --hostname github.com` once with repository access. |
| Public | [CatalinCoroblean/DeployHarbour](https://github.com/CatalinCoroblean/DeployHarbour) | None. Anonymous HTTPS reads, no GitHub account, CLI, or token required. |

Install the correct edition initially; neither updater can switch you between editions. The public edition has its own preview opt-in and verifies that the downloaded executable belongs to the public edition. Open the portable `DeployHarbour.exe` as a normal user from a writable folder. The updater only accepts newer versions with both the executable and its matching SHA-256 file. Installation is opt-in. Stable updates must be Authenticode-signed; unsigned previews require separate opt-in and an explicit warning confirmation. A signed installation requires the same trusted signing certificate on future updates. The updater keeps `DeployHarbour.exe.previous`, restoring it if the replacement cannot start. Settings and library paths stay unchanged.

### Building the public edition

Use Windows x64 and build with:

```powershell
dotnet publish src/Win32Packager.App/Win32Packager.App.csproj -c Release -r win-x64 --self-contained true -p:DeployHarbourUpdateChannel=Public -p:PublishSingleFile=true -o public
```

The official public repo’s workflow selects `Public` automatically. A tag such as `v3.2.0` sets the numeric executable version. Publishing source does not publish a binary. Public CI will build and test but won't expose executable artifacts or release assets until the repository owner has reviewed licensing and third-party redistribution notices, added `THIRD-PARTY-NOTICES.md` covering the actual self-contained build (including .NET/WPF and bundled dependencies), and set the repository variable `DEPLOYHARBOUR_PUBLIC_RELEASES_ENABLED` to `true`. The workflow includes the notices with the executable and checksum. Stable releases need a trusted signing certificate configured on the public repository. For an unsigned public preview only, the owner must explicitly also enable `DEPLOYHARBOUR_ALLOW_UNSIGNED_PUBLIC_PREVIEWS`; the workflow will not attach unsigned files to a stable release.

## Authors

Catalin Coroblean · Claude (Anthropic) · ChatGPT (OpenAI)

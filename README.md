# DeployHarbour

**Package Windows apps for Intune. Review exactly what you’re assigning before you publish.**

[![Windows build and tests](https://github.com/CatalinCoroblean/DeployHarbour/actions/workflows/build.yml/badge.svg?branch=main)](https://github.com/CatalinCoroblean/DeployHarbour/actions/workflows/build.yml)
[Build from source](#build-from-source) · [Operator guide](docs/OPERATOR-GUIDE.md) · [Licence](LICENSE)

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/images/deployment-review-dark.png">
  <source media="(prefers-color-scheme: light)" srcset="docs/images/deployment-review-light.png">
  <img alt="DeployHarbour Deployment Review showing package evidence, a pilot group assignment, and a rollout warning" src="docs/images/deployment-review-dark.png" width="1028">
</picture>

*Deployment Review, captured from the Windows build with sample data. No live tenant is shown.*

## From installer to pilot

| Step | What DeployHarbour shows you |
| --- | --- |
| **Build** | Find or import an installer, record its source and integrity checks, and build the `.intunewin` package. |
| **Test** | Run the install, detection and uninstall on a disposable Windows VM. A VM test runs on the machine where you launch it. |
| **Review** | See the resolved assignments for each tenant, including group exclusions and which older app will be superseded. |
| **Publish** | Confirm the reviewed plan. If copying an older assignment would drop a filter, the review blocks it. |

The review makes read-only Intune calls. It shows configured targets, not how many devices will receive the app. Before expanding a rollout, verify it on enrolled devices using the [production rollout checklist](docs/OPERATOR-GUIDE.md#production-rollout-checklist).

## Build from source

**Public source preview.** There’s no official public executable yet. To try it, clone this repo on Windows x64 and build with the **.NET 10 SDK**:

```powershell
dotnet publish src/Win32Packager.App/Win32Packager.App.csproj -c Release -r win-x64 --self-contained true -p:DeployHarbourUpdateChannel=Public -p:PublishSingleFile=true -o publish
```

Run `publish\DeployHarbour.exe` from a writable folder. The public edition checks for future GitHub releases without a GitHub account or CLI. For Intune sign-in, validation and packaging safety, see the [operator guide](docs/OPERATOR-GUIDE.md).

## Licence and authors

[Free to use at home and at work](LICENSE), including paid consulting. Selling the app or modified copies is not permitted.

Catalin Coroblean · Claude (Anthropic) · ChatGPT (OpenAI)

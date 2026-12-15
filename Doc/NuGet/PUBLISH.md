# Publish AdvancedAIFramework.ReferenceAssemblies

[Run the NuGet workflow](https://github.com/NotAlwaysTrue/AdvancedAIFramework/actions/workflows/nuget.yml) manually from GitHub Actions. Each run builds one .NET 8 package from this repository with the .NET 10 SDK. It includes six compiler references for Barotrauma 1.15.38.1. See [README.md](README.md) for the consumer setup.

The navigation preview uses an explicit `-p:PackageVersion=1.1.1-nav4` for local builds. The workflow reads the project version directly. Align the project, consumer examples and template references before publishing a new version.

## One-time setup

1. Put [nuget.yml](../../.github/workflows/nuget.yml) and the package sources on the default branch (`main`).
2. In [GitHub Environments](https://github.com/NotAlwaysTrue/AdvancedAIFramework/settings/environments), create `nuget`, restrict deployments to the `main` branch and add the environment secret `NUGET_USER`. Use your personal nuget.org profile name, even if the package owner is an organization.
3. In [nuget.org Trusted Publishing](https://www.nuget.org/account/trustedpublishing), select the intended package owner and add a GitHub policy. Use the following values.

| Field | Value |
|---|---|
| Repository owner | `NotAlwaysTrue` |
| Repository | `AdvancedAIFramework` |
| Workflow file | `nuget.yml` |
| Environment | `nuget` |
| Package ID / glob | `AdvancedAIFramework.ReferenceAssemblies` |
| Scope | Allow new packages and versions for the first publish. Allow new versions only afterward. |

Only the publish job can request the short-lived API key via [NuGet Trusted Publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing). No stored API key is needed.

## Run a release

1. Check `PackageVersion` in [the package project](../../NuGet/AdvancedAIFramework.ReferenceAssemblies.csproj) and update the [package README](README.md). Confirm the package owner, license terms and the availability of the intended version on nuget.org. No license is declared in the project.
2. Select **Actions > NuGet reference assemblies > Run workflow**. Leave `publish_version` empty for a build-only run. Download the `reference-package` artifact and compare its SHA-256 with the run summary if testing locally.
3. To publish, run the workflow on `main` and enter the exact version from the project without a leading `v`. This run rebuilds from source, compares all six DLLs with the compiler outputs and verifies the artifact checksum before uploading. A version mismatch or duplicate push fails the run. Pushes, tags and releases never start the workflow.
4. After indexing, update `AdvancedAIFramework.ReferenceAssemblies` in the [template's References.props](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates/blob/main/CsProjectSource/References.props) and build the template using nuget.org.

For a local build with the same checks, run `./NuGet/Pack.ps1` in PowerShell 7. The package stays in `bin/Packages`. Local builds never upload files.

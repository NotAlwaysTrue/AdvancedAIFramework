# Publish AdvancedAIFramework.ReferenceAssemblies

[Run the NuGet workflow](https://github.com/NotAlwaysTrue/AdvancedAIFramework/actions/workflows/nuget.yml) manually from GitHub Actions. Each run builds the .NET 8 contract and reference packages from this repository with the .NET 10 SDK. The reference package includes six compiler references for Barotrauma 1.15.40.0. See [README.md](README.md) for the consumer setup.

The workflow reads `PackageVersion` directly from the project. Use the numeric runtime version in the assembly and manifest. Keep the exact NuGet version including any prerelease suffix in the template package and example dependencies.

## One-time setup

1. Put [nuget.yml](../../.github/workflows/nuget.yml) on the default branch to enable manual dispatch. Keep the workflow and package sources together on each release branch.
2. In [GitHub Environments](https://github.com/NotAlwaysTrue/AdvancedAIFramework/settings/environments), create `nuget`, allow only the exact release branch name `main` and add the environment secret `NUGET_USER`. Use your personal nuget.org profile name, even if the package owner is an organization.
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

1. Check `PackageVersion` in [the package project](../../NuGet/AdvancedAIFramework.ReferenceAssemblies.csproj) and update the [package README](README.md). Confirm the package owner, license terms and the availability of the intended version on nuget.org. Verify that the package declares MIT and includes LICENSE.
2. Select **Actions > NuGet reference assemblies > Run workflow**. Leave `publish_version` empty for a build-only run. Download the `reference-package` artifact and compare its SHA-256 with the run summary if testing locally.
3. To publish, choose the intended branch under **Use workflow from** (for example, `main`) and enter the exact version from the project without a leading `v`. The run pins checkout to the selected commit, verifies the package repository SHA, compares all six DLLs with the compiler outputs and verifies the artifact checksum before uploading. A version mismatch or duplicate push fails the run. Pushes, tags and releases never start the workflow.
4. After indexing, update `AdvancedAIFramework.ReferenceAssemblies` in the [template's References.props](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates/blob/main/CsProjectSource/References.props) and build the template using nuget.org.

For a local build with the same checks, run `./NuGet/Pack.ps1` in PowerShell 7. Both packages stay in `bin/Packages`. Local builds never upload files.

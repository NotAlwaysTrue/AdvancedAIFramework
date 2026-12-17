# AdvancedAIFramework.ReferenceAssemblies

Compile a .NET 8 Barotrauma plugin against [AdvancedAIFramework](https://github.com/NotAlwaysTrue/AdvancedAIFramework). This package contains six compiler reference assemblies for Barotrauma 1.15.38.1.

Add the package to your BaroPlugin project's `CsProjectSource/References.props`.

```xml
<ItemGroup>
  <PackageReference Include="AdvancedAIFramework.ReferenceAssemblies" Version="[1.1.3]" PrivateAssets="all" />
</ItemGroup>
```

NuGet imports `build/AdvancedAIFramework.ReferenceAssemblies.targets`. It uses `PlatformName` (Windows, Linux or Mac) and `BuildTarget` (Client or Server) from the project to select one reference. The reference stays out of the runtime output.

Install the matching AAF runtime separately, load it above your plugin and declare the dependency in `filelist.xml`. AAF uses the built-in WayPoint graph by default. Enable PathFinding Overhaul above AAF for [optional mesh navigation](https://github.com/NotAlwaysTrue/AdvancedAIFramework/blob/main/Doc/COMPAT.md). AAF binds PFO at round start without an additional package reference.

The original AAF 1.1.3 and PFO 1.1.10 releases predate [opt-in obstacle clearance](https://github.com/NotAlwaysTrue/AdvancedAIFramework/blob/main/Doc/NAVIGATION.md#obstacle-clearance). When using updated builds, check the round-start log for `exclusion=True` and `destruction=True`. A successful partial path ends at a working position. Check `NavigationResult.IsPartial` before treating the path as complete.

```xml
<Dependency identifier="aaf" names="AdvancedAIFramework" order="Above" />
```

To build the package from the mod repository root, run the following command. It builds all six projects and writes one package to `bin/Packages`.

```powershell
dotnet pack NuGet/AdvancedAIFramework.ReferenceAssemblies.csproj -c Release -o bin/Packages
```

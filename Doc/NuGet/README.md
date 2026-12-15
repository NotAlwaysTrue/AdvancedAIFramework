# AdvancedAIFramework.ReferenceAssemblies

Compile a .NET 8 Barotrauma plugin against [AdvancedAIFramework](https://github.com/NotAlwaysTrue/AdvancedAIFramework). This package contains six compiler reference assemblies for Barotrauma 1.15.38.1.

Add the package to your BaroPlugin project's `CsProjectSource/References.props`.

```xml
<ItemGroup>
  <PackageReference Include="AdvancedAIFramework.ReferenceAssemblies" Version="[1.1.1-nav4]" PrivateAssets="all" />
</ItemGroup>
```

NuGet imports `build/AdvancedAIFramework.ReferenceAssemblies.targets`. It uses `PlatformName` (Windows, Linux or Mac) and `BuildTarget` (Client or Server) from the project to select one reference. The reference stays out of the runtime output.

The local navigation preview adds shared character control and route execution. Install the matching mod separately, load it above your plugin and declare the dependency in `filelist.xml`. AAF provides live navigation via the built-in WayPoint graph. With PathFinding Overhaul 1.1.7 enabled, AAF automatically activates its built-in PFO compatibility module. No additional reference is needed.

```xml
<Dependency identifier="aaf" names="AdvancedAIFramework" order="Above" />
```

To build the package from the mod repository root, run the following command. It builds all six projects and writes one package to `bin/Packages`.

```powershell
dotnet pack NuGet/AdvancedAIFramework.ReferenceAssemblies.csproj -c Release -p:PackageVersion=1.1.1-nav4 -o bin/Packages
```

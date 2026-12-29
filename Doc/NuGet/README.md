# AdvancedAIFramework.ReferenceAssemblies

Compile a .NET 8 Barotrauma plugin against [AdvancedAIFramework](https://github.com/NotAlwaysTrue/AdvancedAIFramework). This package contains six compiler reference assemblies for Barotrauma 1.15.40.0.

Reference AdvancedAIFramework.Contracts in a separate net8.0 strategy project and set AafPolicyProject to true. Keep the game and host libraries in your plugin project. AAF deploys the single contracts DLL. See the [AAF 3 migration guide](https://github.com/NotAlwaysTrue/AdvancedAIFramework/blob/main/Doc/PERCEPTION.md).

Add the reference package to your BaroPlugin project's `CsProjectSource/References.props`.

```xml
<ItemGroup>
  <PackageReference Include="AdvancedAIFramework.ReferenceAssemblies" Version="[3.0.0-preview.3]" PrivateAssets="all" />
</ItemGroup>
```

NuGet imports `build/AdvancedAIFramework.ReferenceAssemblies.targets`. It uses `PlatformName` (Windows, Linux or Mac) and `BuildTarget` (Client or Server) from the project to select one reference. The reference stays out of the runtime output.

Install the matching AAF runtime separately, load it above your plugin and declare the dependency in `filelist.xml`. AAF uses the built-in WayPoint graph by default. Enable PathFinding Overhaul above AAF for [optional mesh navigation](https://github.com/NotAlwaysTrue/AdvancedAIFramework/blob/main/Doc/COMPAT.md). AAF binds PFO at round start without an additional package reference.

AAF 3.0.0-preview.3 and PFO 2.2.0 support [opt-in obstacle clearance](https://github.com/NotAlwaysTrue/AdvancedAIFramework/blob/main/Doc/NAVIGATION.md#obstacle-clearance). Check NavigationServices.Current.Capabilities for Exclusions and Destruction. A partial path can end at a work point or a door that requires a separate live wait. Check `NavigationResult.IsPartial` before treating the path as complete.

```xml
<Dependency identifier="aaf" names="AdvancedAIFramework" order="Above" />
```

To build the package from the mod repository root, run the following command. It builds all six projects and writes the contract and reference packages to `bin/Packages`.

```powershell
& ./NuGet/Pack.ps1
```

## License

Original code and documentation are available under the [MIT License](https://github.com/NotAlwaysTrue/AdvancedAIFramework/blob/main/LICENSE). Third-party code and game assets remain subject to their own terms.

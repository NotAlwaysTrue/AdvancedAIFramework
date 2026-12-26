# AdvancedAIFramework

[AAF 3 policy migration and perception](Doc/PERCEPTION.md) · [Navigation compatibility](Doc/COMPAT.md)

AdvancedAIFramework (AAF) runs C# agents in Barotrauma. Your mod supplies the policy. AAF schedules decisions, coordinates teams and drives human bots in single player or on the multiplayer server. Enabling AAF alone leaves existing AI in control.

## Start here

1. [Build AAF and bind an agent](Doc/README.md) for Barotrauma 1.15.40.0 and .NET 8.
2. [Generate a mod](https://github.com/NotAlwaysTrue/AdvancedAIFramework.Templates) with the matching `3.0.0-preview.1` compiler references.
3. Enable AAF above the mod. For mesh navigation, enable PathFinding Overhaul 2.1.1 above AAF. Otherwise AAF uses the game's WayPoint graph.

[Input resources and ladder fire](Doc/NAVIGATION.md#input-resources-and-ladder-fire) explains how a policy can aim and fire during a bounded pause on an eligible climb. The feature is opt-in for each agent.

## Developer guides

- [Custom data sources, sensor signals and actions](Doc/CUSTOM.md)
- [Runtime, threading and console commands](Doc/README.md#lifecycle-and-threading)
- [Background JIT warmup and the local `aaf_jit` switch](Doc/README.md#jit-warmup)
- [Centralized team decisions and exclusive reservations](Doc/GROUPS.md)
- [Character movement, route queries and custom interpreters](Doc/NAVIGATION.md)
- [Optional PFO integration and deployment](Doc/COMPAT.md)
- [Compiler references](Doc/NuGet/README.md) and [NuGet publishing](Doc/NuGet/PUBLISH.md)

## License

Original code and documentation are available under the [MIT License](https://github.com/NotAlwaysTrue/AdvancedAIFramework/blob/main/LICENSE). Third-party code and game assets remain subject to their own terms.

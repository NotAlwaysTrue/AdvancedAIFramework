# Vanilla combat during AAF navigation (preview)

A human bot can use the game's combat objectives while AAF controls its route. This is opt-in per binding. Grant permission at binding and choose `new ActionIntent(Movement.Navigate, point, Fire: new(Attack.Vanilla, 0))` in the policy. The console changes permission only. In multiplayer the server owns the decision.

```csharp
var agent = new CharacterAgent(bot) { EnableVanillaCombat = true };
agent.SetGoal(destination);
```

Bind this instance with the [isolated navigation policy](PERCEPTION.md). Read `agent.CombatState` and `agent.CombatTargetId` on the simulation thread. To change an existing binding, run `aaf_list` in single player or on the server. Use the individual binding ID from that list, even for group members.

```text
aaf_combat 12 on
aaf_combat 12
aaf_combat 12 off
```

Turning the option off leaves the current navigation assignment in place. The switch lasts for this binding. Pausing or unbinding returns control to the game's AI when the next unclaimed controller update runs. A group member change can also invalidate the group plan.

| State | Meaning |
|---|---|
| Disabled | No active mixed control. Check the enabled flag separately after a pause or release. |
| Unsupported | The bot's controller is not a `HumanAIController`. |
| Deferred | A conflicting interaction, selection, input, locomotion state or crew AI setting prevents the combat update. |
| Watching | The game has no eligible combat objective to execute this step. |
| Active | A native combat objective ran for the reported target. This can include observing or waiting. It does not establish a hit. |
| Faulted | The bridge logged an exception and stopped updating combat on this binding. Investigate the cause before creating a fresh binding. |

## Scope

AAF does not check the game version before running vanilla combat. The bridge uses game internals that may change between releases.

The bridge uses native perception, objective sorting and updates, and the current human combat objective or the first combat child of a fight-intruders objective. It checks for visible enemies even aboard a friendly submarine for unescorted bots. Objective updates can change the game's objective list and inventory. The bridge does not run the full human controller or recursively execute pursuit, retreat or item-fetching objectives. The movement assignment keeps priority. Full-controller Harmony postfixes remain skipped on claimed steps.

For the Vanilla source, grounded walking and stationary steps are eligible. This includes Stop, waiting for a path without other interactions and holding a station. The assigned route remains in force when an enemy leaves weapon range. A native combat objective can keep aiming without hitting the target, especially when it would normally move to adjust distance. Swimming, falling, clearance, queuing and crouching defer combat. Climbing, dropping, route operations, selected stations and conflicting input take priority. Existing navigation rules still apply to waiting for a path, arrival and holding a station. Set `YieldToVanillaCombat` to allow temporary native movement and automatic route recovery. An explicit Return during a yield suppresses that recovery. For a specific target choose the separate Policy source. Its opt-in [ladder fire](NAVIGATION.md#input-resources-and-ladder-fire) requires a verified navigation segment. It does not require PathFinding Overhaul.

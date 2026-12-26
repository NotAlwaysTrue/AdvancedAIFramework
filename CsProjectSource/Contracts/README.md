# AdvancedAIFramework.Contracts

Set `AafPolicyProject` to true in a separate net8.0 class library. Reference only this package and the .NET runtime. Implement ICharacterPolicy, IBatchCharacterPolicy or ITeamPolicy. The game plugin registers policies through CharacterPolicies. Ship the policy assembly in the consuming mod. AAF supplies the shared contract assembly at runtime.

Treat observations as evidence at their capture step. Keep memory per ObserverScope. Missing readings are unknown. A contact is an expiring, observer-local permission to request an action, never an entity ID. See the AAF perception migration guide for delivery semantics.

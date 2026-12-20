using Barotrauma;
using Barotrauma.Items.Components;
using System.Xml.Linq;

// Count actual virtual dispatch independently of AAF's combat ledger.
internal interface ITrialWeapon
{
    int Calls { get; }
}

internal sealed class TrialBlade(Item item, ContentXElement element) : MeleeWeapon(item, element), ITrialWeapon
{
    public int Calls { get; private set; }
    public override bool Use(float deltaTime, Character character = null)
    {
        Calls++;
        return base.Use(deltaTime, character);
    }
}

internal sealed class TrialGun(Item item, ContentXElement element) : RangedWeapon(item, element), ITrialWeapon
{
    public int Calls { get; private set; }
    public override bool Use(float deltaTime, Character character = null)
    {
        Calls++;
        return base.Use(deltaTime, character);
    }
}

internal sealed class TrialTorch(Item item, ContentXElement element) : RepairTool(item, element), ITrialWeapon
{
    public int Calls { get; private set; }
    public override bool Use(float deltaTime, Character character = null)
    {
        Calls++;
        return base.Use(deltaTime, character);
    }
}

internal static class DerivedWeapons
{
    // Replace the component on a private copy. A vanilla sibling would mask a failed lookup.
    internal static Item Create(ItemPrefab original, Character actor, string name, Action<string> log)
    {
        var xml = new XElement(original.ConfigElement.Element);
        var component = xml.Elements().Single(e => e.Name.LocalName is "MeleeWeapon" or "RangedWeapon" or "RepairTool");
        string baseName = component.Name.LocalName;
        string type = name switch
        {
            "switchable" or "wrongammo" => "SwitchableRangedWeapon",
            "backpack" => "BackpackFedWeapon",
            "blade" => nameof(TrialBlade),
            "tool" => nameof(TrialTorch),
            _ => nameof(TrialGun)
        };
        component.Name = type;
        if (name == "wrongammo") component.SetAttributeValue("switchableProjectiles", "shotgunammo");
        if (name == "backpack")
        {
            component.SetAttributeValue("allowedBackPackTags", "largemobilecontainer");
            component.SetAttributeValue("allowedProjectileTags", "revolverammo");
            component.Elements("RequiredItems").Remove();
        }
        var prefab = new ItemPrefab(new ContentXElement(original.ConfigElement.ContentPackage, xml), (ItemFile)original.ContentFile);
        var item = new Item(prefab, actor.Position, actor.Submarine);
        ItemComponent found = baseName switch
        {
            "MeleeWeapon" => item.GetComponent<MeleeWeapon>(),
            "RepairTool" => item.GetComponent<RepairTool>(),
            _ => item.GetComponent<RangedWeapon>()
        };
        if (found?.GetType().Name != type || item.GetComponents<ItemComponent>().Count(
                c => c is MeleeWeapon or RepairTool or RangedWeapon) != 1)
            throw new Exception($"Expected one {type}, got {found?.GetType()}");
        log($"LOOKUP {name} base={baseName} actual={found.GetType().FullName} assembly={found.GetType().Assembly.ManifestModule.ModuleVersionId}");
        return item;
    }
}

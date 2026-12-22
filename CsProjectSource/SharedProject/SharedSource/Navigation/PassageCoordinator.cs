using Microsoft.Xna.Framework;

namespace AdvancedAIFramework.Navigation;

public interface IPassageReservationService
{
    bool Request(ushort character,ushort passage,long step,bool occupied,bool inside);
    void Release(ushort character);
    void Clear();
}

/// <summary>Simulation-thread queue. A grant never overrides physical occupancy.</summary>
public interface IPassagePressure
{
    bool TryGetWaitingCount(ushort passage, ushort exceptActor, out int count);
}

public sealed class PassageCoordinator : IPassageReservationService, IPassagePressure
{
    private readonly Dictionary<ushort,(ushort Passage,long Step)> requests = [];
    private readonly Dictionary<ushort,ushort> owners = [];
    public int Count => requests.Count;

    public bool TryGetWaitingCount(ushort passage, ushort exceptActor, out int count)
    {
        count = 0;
        if (owners.GetValueOrDefault(passage) != exceptActor) return false;
        foreach (var pair in requests)
            if (pair.Key != exceptActor && pair.Value.Passage == passage) count++;
        return true;
    }
    public void Release(ushort character)
    {
        if (requests.Remove(character,out var old) && owners.GetValueOrDefault(old.Passage) == character)
            owners.Remove(old.Passage);
    }
    public void Clear() { requests.Clear(); owners.Clear(); }
    public bool Request(ushort character,ushort passage,long step,bool occupied,bool inside)
    {
        if (!requests.TryGetValue(character,out var previous) || previous.Passage != passage)
        {
            Release(character);
            requests[character] = (passage,step);
        }
        if (inside) { owners[passage] = character; return true; }
        if (occupied) return false;
        if (owners.TryGetValue(passage,out var owner)) return owner == character;
        var first = requests.Where(p => p.Value.Passage == passage).MinBy(p => (p.Value.Step,p.Key));
        // Wait one simulation step so callers arriving in the same tick are ordered by ID.
        if (first.Value.Step >= step || first.Key != character) return false;
        owners[passage] = character;
        return true;
    }
}

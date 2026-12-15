using System.Collections.Immutable;
using AdvancedAIFramework.API;
using AdvancedAIFramework.Scheduling;

namespace AdvancedAIFramework.Runtime;

// Each round owns its results. Late continuations cannot write to the coordinator or a later round.
internal sealed class GroupCollection<G, T>(GroupSnapshot<G, T> basis)
{
    private readonly int[] ready = new int[basis.Members.Length];
    private readonly ObservationResult<T>[] results = new ObservationResult<T>[basis.Members.Length];
    private ObservationResult<G> global;
    internal GroupSnapshot<G, T> Snapshot { get; private set; } = null!;
    internal ObservationStatus Status { get; private set; }
    internal string? Reason { get; private set; }

    internal int ReadyMembers
    {
        get
        {
            int count = 0;
            for (int i = 0; i < ready.Length; i++) count += Volatile.Read(ref ready[i]);
            return count;
        }
    }

    internal string Missing
    {
        get
        {
            for (int i = 0; i < ready.Length; i++)
                if (Volatile.Read(ref ready[i]) == 0) return $"member #{basis.Members[i].Key.BindingId}";
            return "global observation";
        }
    }

    internal async Task Collect(Request request, IGroupObservationEnricher<G, T>? team, int budget,
        IObservationEnricher<T>?[] members, CancellationToken token)
    {
        // Start every query in this call, before the first suspension of the outer method.
        var tasks = new List<Task>();
        if (team != null) tasks.Add(ReadGlobal(team, budget, token));
        else global = new(ObservationStatus.Ready, basis.Global);
        for (int i = 0; i < members.Length; i++)
        {
            // A synchronous part of an earlier query may have detached the rest of the roster.
            if (request.Cancelled) break;
            if (members[i] is { } enricher) tasks.Add(ReadMember(i, enricher, token));
            else ready[i] = 1;
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (Volatile.Read(ref request.Cancelled)) return;
        Status = global.Status;
        Reason = global.Reason;
        if (Status == ObservationStatus.Ready && global.Observation is null)
        {
            Status = ObservationStatus.Skip;
            Reason = "Missing enriched global observation";
        }
        if (Status == ObservationStatus.Failed) return;
        ImmutableArray<GroupMember<T>>.Builder? enriched = null;
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i] == null) continue;
            var result = results[i];
            if (result.Status != ObservationStatus.Ready || result.Observation is null)
            {
                Status = result.Status == ObservationStatus.Ready ? ObservationStatus.Skip : result.Status;
                Reason = $"Member #{basis.Members[i].Key.BindingId} {Status} {result.Reason}".TrimEnd();
                if (Status == ObservationStatus.Failed) return;
                continue;
            }
            enriched ??= basis.Members.ToBuilder();
            enriched[i] = basis.Members[i] with { Observation = result.Observation };
        }
        if (Status == ObservationStatus.Ready)
            Snapshot = basis with { Global = global.Observation!, Members = enriched?.MoveToImmutable() ?? basis.Members };
    }

    private async Task ReadGlobal(IGroupObservationEnricher<G, T> team, int budget, CancellationToken token)
        => global = await team.EnrichAsync(basis, budget, token).ConfigureAwait(false);

    private async Task ReadMember(int i, IObservationEnricher<T> enricher, CancellationToken token)
    {
        var result = await enricher.EnrichAsync(basis.Members[i].Observation, token).ConfigureAwait(false);
        results[i] = result;
        if (result.Status == ObservationStatus.Ready && result.Observation is not null) Volatile.Write(ref ready[i], 1);
    }
}

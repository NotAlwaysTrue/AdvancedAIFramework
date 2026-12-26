using System.Reflection;
using System.Reflection.Emit;
using Barotrauma.Items.Components;
using HarmonyLib;

namespace AdvancedAIFramework;

// Optional process-wide optimizations. The game and other mods can use these
// methods even when no agent is bound. Keep installation separate from control.
internal static class NativePower
{
    internal static bool VoltageApplied { get; private set; }
    internal static bool ConnectionsApplied { get; private set; }

    internal static void Install(Harmony harmony,Action<string> report)
    {
        var mode=Environment.GetEnvironmentVariable("AAF_NATIVE_POWER");
        if (mode is not ("1" or "voltage")) return;
        VoltageApplied=ConnectionsApplied=false;
        TryPatch(nameof(RewriteVoltage),()=>AccessTools.PropertyGetter(typeof(Powered),nameof(Powered.Voltage)),
            ()=>VoltageApplied);
        if (mode=="1")
            TryPatch(nameof(RewriteConnections),()=>AccessTools.Method(typeof(PowerTransfer),"RefreshConnections",Type.EmptyTypes),
                ()=>ConnectionsApplied);

        void TryPatch(string name,Func<MethodInfo> find,Func<bool> applied)
        {
            try
            {
                var target=find();
                if (target==null || Harmony.GetPatchInfo(target)?.Transpilers.Count>0)
                {
                    report($"AAF {name} skipped (missing method or existing transpiler)");
                    return;
                }
                harmony.Patch(target,transpiler:new HarmonyMethod(typeof(NativePower),name));
                if (!applied()) report($"AAF {name} skipped (unrecognized method)");
            }
            catch (Exception error) { report($"AAF {name} unavailable: {error.Message}"); }
        }
    }

    // Reuse the dirty bit from the first probe. The original branch that adds
    // missing entries, propagation, and reset of the bit all remain intact.
    private static IEnumerable<CodeInstruction> RewriteConnections(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        ConnectionsApplied=false;
        var code=instructions.ToList();
        var flags=AccessTools.Field(typeof(PowerTransfer),"connectionDirty");
        var type=typeof(Dictionary<Connection,bool>);
        if (flags?.FieldType!=type) return code;
        var contains=AccessTools.Method(type,nameof(Dictionary<Connection,bool>.ContainsKey));
        int i=code.FindIndex(c=>c.Calls(contains));
        if (i<3 || i+12>=code.Count || code[i-3].opcode!=OpCodes.Ldarg_0 ||
            !code[i-2].LoadsField(flags) || code[i-1].opcode!=OpCodes.Ldloc_2 ||
            (code[i+1].opcode!=OpCodes.Brtrue_S && code[i+1].opcode!=OpCodes.Brtrue) ||
            code[i+1].operand is not Label label || !code[i+8].labels.Contains(label) ||
            code[i+2].opcode!=OpCodes.Ldarg_0 || !code[i+3].LoadsField(flags) ||
            code[i+4].opcode!=OpCodes.Ldloc_2 || code[i+5].opcode!=OpCodes.Ldc_I4_1 ||
            !code[i+6].Calls(AccessTools.PropertySetter(type,"Item")) ||
            (code[i+7].opcode!=OpCodes.Br_S && code[i+7].opcode!=OpCodes.Br) ||
            code[i].labels.Count!=0 || code[i+8].opcode!=OpCodes.Ldarg_0 || !code[i+9].LoadsField(flags) ||
            code[i+10].opcode!=OpCodes.Ldloc_2 || !code[i+11].Calls(AccessTools.PropertyGetter(type,"Item")) ||
            (code[i+12].opcode!=OpCodes.Brfalse && code[i+12].opcode!=OpCodes.Brfalse_S)) return code;

        var bit=generator.DeclareLocal(typeof(bool));
        code[i+8].opcode=OpCodes.Ldloc;
        code[i+8].operand=bit;
        for (int n=i+9;n<=i+11;n++) { code[n].opcode=OpCodes.Nop; code[n].operand=null; }
        code[i].operand=AccessTools.Method(type,nameof(Dictionary<Connection,bool>.TryGetValue));
        code.Insert(i,new CodeInstruction(OpCodes.Ldloca,bit));
        ConnectionsApplied=true;
        return code;
    }

    // Keep the game's input handling, fallback, predicate, selector and all branches.
    // Only change the representation of the temporary Where query in the getter.
    internal readonly record struct Query(IEnumerable<Connection> Source,Func<Connection,bool> Predicate);

    private static Query Filter(IEnumerable<Connection> source,Func<Connection,bool> predicate) => new(source,predicate);

    internal static bool Any(Query query)
    {
        if (query.Source is not List<Connection> outputs) return query.Source.Where(query.Predicate).Any();
        foreach (var output in outputs)
            if (query.Predicate(output)) return true;
        return false;
    }

    internal static float Average(Query query,Func<Connection,float> select)
    {
        if (query.Source is not List<Connection> outputs) return query.Source.Where(query.Predicate).Average(select);
        // Enumerable.Average over Single uses a double accumulator. Preserve the
        // order, repeated outputs, and the original second walk after Any.
        double sum=0;
        int count=0;
        foreach (var output in outputs)
        {
            if (!query.Predicate(output)) continue;
            float value=select(output);
            sum=count==0 ? value : sum+value;
            count++;
        }
        if (count==0) throw new InvalidOperationException("Sequence contains no elements");
        return (float)(sum/count);
    }

    private static IEnumerable<CodeInstruction> RewriteVoltage(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        VoltageApplied=false;
        var code=instructions.ToArray();
        Func<IEnumerable<Connection>,Func<Connection,bool>,IEnumerable<Connection>> where=Enumerable.Where;
        Func<IEnumerable<Connection>,bool> any=Enumerable.Any;
        Func<IEnumerable<Connection>,Func<Connection,float>,float> average=Enumerable.Average;
        int i=Array.FindIndex(code,c=>c.Calls(where.Method));
        // The compiler stores the filtered outputs in local zero. Only accept
        // the two immediate uses followed by the cached selector and a return.
        if (i<0 || i+16>=code.Length || code[i+1].opcode!=OpCodes.Stloc_0 ||
            code[i+2].opcode!=OpCodes.Ldloc_0 || !code[i+3].Calls(any.Method) ||
            (code[i+4].opcode!=OpCodes.Brfalse_S && code[i+4].opcode!=OpCodes.Brfalse) ||
            code[i+5].opcode!=OpCodes.Ldloc_0 || code[i+6].opcode!=OpCodes.Ldsfld ||
            code[i+7].opcode!=OpCodes.Dup || (code[i+8].opcode!=OpCodes.Brtrue_S && code[i+8].opcode!=OpCodes.Brtrue) ||
            code[i+9].opcode!=OpCodes.Pop || code[i+10].opcode!=OpCodes.Ldsfld ||
            code[i+11].opcode!=OpCodes.Ldftn || code[i+12].opcode!=OpCodes.Newobj ||
            code[i+13].opcode!=OpCodes.Dup || code[i+14].opcode!=OpCodes.Stsfld ||
            !code[i+15].Calls(average.Method) || code[i+16].opcode!=OpCodes.Ret) return code;

        var local=generator.DeclareLocal(typeof(Query));
        code[i].operand=AccessTools.Method(typeof(NativePower),nameof(Filter));
        code[i+1].opcode=OpCodes.Stloc;
        code[i+1].operand=local;
        code[i+2].opcode=code[i+5].opcode=OpCodes.Ldloc;
        code[i+2].operand=code[i+5].operand=local;
        code[i+3].operand=AccessTools.Method(typeof(NativePower),nameof(Any));
        code[i+15].operand=AccessTools.Method(typeof(NativePower),nameof(Average));
        VoltageApplied=true;
        return code;
    }
}

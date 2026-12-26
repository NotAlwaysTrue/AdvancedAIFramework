#if CLIENT
using AdvancedAIFramework.Contracts;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using System.Diagnostics;

// Isolated, fixed-cadence pressure sources. No fixture objects escape into the policy assembly.
internal sealed partial class PerceptionCost
{
    private static PerceptionCost activeStress;
    private static long shotTime, shotBytes;
    private static Exception launchError;
    private static int launches;
    private readonly List<Item> panels=[];
    private readonly List<RangedWeapon> guns=[];
    private readonly HashSet<long> operators=[];
    private readonly HashSet<long> firstFrames=[];
    private int repetitions=3, rooms, shotEvents, badPanels, completePanels, firstGaps;
    private long initialOverflow;
    private bool firing, displays, large, surge, cycleAll;
    private static long mapTime, characterTime, pluginTime;
    private static void MapEnd(long __state) => mapTime+=Stopwatch.GetTimestamp()-__state;
    private static void CharactersEnd(long __state)
    {
        characterTime+=Stopwatch.GetTimestamp()-__state;
        if (details!=null) detail.CharactersStart=__state;
    }
    private static void PluginEnd(long __state) => pluginTime+=Stopwatch.GetTimestamp()-__state;
    private Hull[] varying;
    private long anchor;
    private int powerOff, restored, fresh;

    private void PrepareStress(string[] args)
    {
        surge=args[0]=="surge";
        cycleAll=surge && args.Length>=11 && args[10]=="1";
        if (cycleAll) log("CYCLE simultaneous");
        firing=surge || args[0] is "barrage" or "combined";
        displays=surge || args[0] is "panels" or "combined";
        large=surge || args[0] is "giant" or "combined";
        if (!firing && !displays && !large) return;
        activeStress=this;
        warmup=int.Parse(args[2]);
        samples=new Step[int.Parse(args[3])];
        repetitions=int.Parse(args[4]);
        rooms=Hull.HullList.Count(h=>h.Submarine==Submarine.MainSub && !h.Removed);
        log($"MAP rooms={rooms} items={Item.ItemList.Count} targets={AITarget.List.Count} runs={repetitions}");
        int expectedBoxes=large ? 512*(args.Length>=7 ? int.Parse(args[6]) : 4) : 0;
        if (args.Length>=6 && args[5]=="1")
        {
            details=new Detail[samples.Length];
            int boxes=Item.ItemList.Count(i=>i.CurrentHull?.RoomName.StartsWith("Annex ")==true &&
                i.Submarine==Submarine.MainSub && i.Prefab.Identifier=="junctionbox");
            log($"DETAIL annex_boxes={boxes} expected={expectedBoxes}");
            if (boxes!=expectedBoxes) throw new Exception("Unexpected annex load");
        }
        if (rooms!=(large ? 557 : 45) || large && AITarget.List.Count<expectedBoxes)
            throw new Exception("Unexpected map load");
    }

    private static void ShotStart(out (long Time,long Bytes) __state)
        => __state=(Stopwatch.GetTimestamp(),GC.GetAllocatedBytesForCurrentThread());

    private static void ShotEnd((long Time,long Bytes) __state)
    {
        shotTime+=Stopwatch.GetTimestamp()-__state.Time;
        shotBytes+=GC.GetAllocatedBytesForCurrentThread()-__state.Bytes;
        launches++;
    }

    private static void GameStart(out long __state)
    {
        if (details!=null) BeginDetail();
        __state=Stopwatch.GetTimestamp();
        mapTime=characterTime=pluginTime=0;
        launches=0;
        shotTime=shotBytes=0;
        if (activeStress is { firing:true } cost && count%4==0 && launchError==null)
        {
            try { cost.Fire(); }
            catch (Exception ex) { launchError=ex; }
            if (details!=null) detail.Fire=Stopwatch.GetTimestamp()-__state;
        }
    }

    private static Item NewItem(string name,Character actor) =>
        new(ItemPrefab.Prefabs[name.ToIdentifier()],actor.Position+new Vector2(12,0),actor.Submarine);

    private void BeginStress()
    {
        operators.Clear();
        firstFrames.Clear();
        shotEvents=completePanels=badPanels=firstGaps=0;
        initialOverflow=0;
        if (surge)
        {
            powerOff=restored=fresh=0;
            anchor=handles[0].Context.SimulationStep;
            varying=Hull.HullList.Where(h=>h.Submarine==Submarine.MainSub && h.RoomName.StartsWith("Annex "))
                .OrderBy(h=>h.RoomName,StringComparer.Ordinal).Take(16).ToArray();
            if (varying.Length!=16) throw new Exception("Missing remote rooms");
        }
        if (displays && panels.Count==0)
        foreach (var actor in crew)
        {
            var panel=NewItem("statusmonitor",actor);
            panel.GetComponent<Holdable>()?.AttachToWall();
            // A status monitor can start losing condition after 120 seconds.
            // Keep only the synthetic matrix stations at their initial health.
            // Power transitions and ordinary AAF interaction checks still apply.
            if (matrix>0 && panel.GetComponent<Repairable>() is { } component)
                component.DeteriorationSpeed=0;
            var display=panel.GetComponent<MiniMap>();
            display.RequireWaterDetectors=display.RequireOxygenDetectors=false;
            display.PoweredByTinkering=true;
            panels.Add(panel);
        }
        if (firing && guns.Count==0)
        for (int i=0;i<8;i++)
        {
            var actor=crew[2*i];
            foreach (var held in actor.HeldItems.ToArray()) held.Drop(actor);
            var weapon=NewItem("revolver",actor);
            var gun=weapon.GetComponent<RangedWeapon>();
            gun.Reload=gun.ReloadSkillRequirement=0;
            if (!actor.Inventory.TryPutItem(weapon,actor,[InvSlotType.RightHand],false))
                throw new Exception("Unable to equip fixture weapon");
            guns.Add(gun);
        }
        DrivePanels();
    }

    private void Fire()
    {
        for (int i=0;i<guns.Count;i++)
        {
            var actor=crew[2*i];
            var gun=guns[i];
            var round=NewItem("revolverround",actor);
            var projectile=round.GetComponent<Projectile>();
            projectile.Hitscan=false;
            if (!gun.Item.OwnInventory.TryPutItem(round,actor,createNetworkEvent:false))
                throw new Exception("Unable to reload fixture weapon");
            actor.SetInput(InputType.Aim,false,true);
            bool used=gun.Use(1f/60,actor);
            if (!used || gun.LastProjectile!=projectile || projectile.User!=actor)
                throw new Exception($"No fixture launch tick={count} gun={i} use={used} timer={gun.ReloadTimer} aim={actor.IsKeyDown(InputType.Aim)} round={gun.LastProjectile==projectile} user={projectile.User==actor}");
            // Exercise the real launch and its acoustic hook without destroying the test decks.
            round.Remove();
        }
    }

    private void DrivePanels()
    {
        if (launchError!=null) throw new Exception("Stress fixture failed",launchError);
        for (int i=0;i<panels.Count;i++)
        {
            crew[i].SelectedItem=panels[i];
            if (!surge) continue;
            var display=panels[i].GetComponent<MiniMap>();
            display.PoweredByTinkering=Powered(cycleAll || i==0,count);
            if (!display.PoweredByTinkering) display.Voltage=0;
        }
        if (surge)
            foreach (var room in varying) room.OxygenPercentage=Oxygen(count);
    }

    private static bool Powered(bool first,long tick) => tick>=30 && !(first && tick%300 is >=150 and <168);
    private static int Oxygen(long tick) => 20+(int)(tick%40+40)%40;

    private void CheckPower(ObservationFrame frame,int values)
    {
        long tick=frame.Step-anchor-warmup-1;
        bool first=cycleAll || frame.Scope.Binding==handles[0].Id;
        if (!Powered(first,tick))
        {
            if (values!=0) throw new Exception($"Unpowered panel tick={tick} values={values}");
            if (tick>=30) powerOff++;
            return;
        }
        var oxygen=frame.Readings.FirstOrDefault(r=>r.Device==varying[0].RoomName && r.Field=="oxygen");
        if (values!=rooms*2 || !int.TryParse(oxygen.Value,out int actual) || Math.Abs(actual-Oxygen(tick))>1 ||
            !frame.Delta.Events.Any(e=>e.Reading==oxygen))
        {
            int i=handles.FindIndex(h=>h.Id==frame.Scope.Binding);
            var panel=panels[i];
            throw new Exception($"Missing fresh level tick={tick} values={values} oxygen={oxygen.Value} expected={Oxygen(tick)} " +
                $"station={i} currentCondition={panel.ConditionPercentage} selected={crew[i].SelectedItem==panel} " +
                $"powered={panel.GetComponent<MiniMap>().HasPower} interact={crew[i].CanInteractWith(panel,false)}");
        }
        if (first && tick%300 is >=168 and <174) restored++;
        fresh++;
    }

    private void CheckStress(ObservationFrame frame)
    {
        if (activeStress==null) return;
        bool first=firstFrames.Add(frame.Scope.Binding);
        if (first && large && displays && frame.Delta.MissingFrom is 1)
        {
            firstGaps++;
            initialOverflow+=frame.Delta.MissingThrough.Value;
        }
        foreach (var e in frame.Delta.Events)
            if (e.Sound is { Category:SoundClass.Gunshot }) shotEvents++;
        if (!displays || count<0) return;
        int values=0;
        foreach (var reading in frame.Readings)
        {
            if (reading.Source!=Source.Monitor) continue;
            if (reading.Step!=frame.Step) throw new Exception("Stale direct sample");
            values++;
        }
        if (surge)
        {
            CheckPower(frame,values);
            if (values==0) return;
        }
        if (values==rooms*2) { completePanels++; operators.Add(frame.Scope.Binding); }
        else badPanels++;
    }

    private void FinishStress()
    {
        if (activeStress==null) return;
        int fired=samples.Sum(s=>s.Launches);
        log(FormattableString.Invariant($"STRESS repeat={repeat+1} rooms={rooms} shots={fired} shot_events={shotEvents} operators={operators.Count} full={completePanels} incomplete={badPanels} initial_gaps={firstGaps} initial_lost={initialOverflow} shot_peak_us={Us(samples.Max(s=>s.Shot)):F1}"));
        if (surge)
        {
            if (matrix>0 && panels.Any(panel=>panel.ConditionPercentage<100))
                throw new Exception("Matrix station lost condition");
            log($"SURGE fresh={fresh} revoked={powerOff} restored={restored}");
            if (cycleAll && (powerOff<crew.Count*3 || restored<crew.Count))
                throw new Exception("Missing simultaneous monitor cycles");
            if (fresh==0 || powerOff==0 || restored==0 || missing!=0 ||
                samples.Any(s=>s.Map<=0 || s.Characters<=0 || s.Plugin<=0))
                throw new Exception("Surge validation failed");
        }
        if (firing && (fired!=((samples.Length+3)/4)*guns.Count || shotEvents==0) ||
            displays && (operators.Count!=crew.Count || badPanels!=0))
            throw new Exception("Inactive stress source");
    }
}
#endif
